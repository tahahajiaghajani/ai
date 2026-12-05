using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

public sealed record ImportRowInput
{
    public int Row { get; init; }
    public string? Username { get; init; }
    public string? DisplayName { get; init; }
    public string? Email { get; init; }
    public string? Mobile { get; init; }
    public string? NationalCode { get; init; }
    public string? EmployeeNo { get; init; }
    public string? Title { get; init; }
    public string? OrgUnit { get; init; }
    public string? Manager { get; init; }
    public string? Groups { get; init; }
    public string? Status { get; init; }
    public string? Password { get; init; }
    /// <summary>A JsonObject, not a dictionary: the API's naming policy would rename dictionary keys (branch_code → branchCode).</summary>
    public JsonObject? Attributes { get; init; }
}

/// <param name="Mode">create (new accounts only) | upsert (existing usernames are updated; empty cells keep the stored value)</param>
/// <param name="Source">local | ldap (accounts that will sign in through Active Directory)</param>
public sealed record ImportCommitInput(List<ImportRowInput>? Rows, string? Mode, bool GeneratePasswords, string? Source);

/// <summary>
/// Bulk users from Excel (.xlsx) or CSV: the file is parsed and every row validated (preview with per-row errors and
/// the action it will take), then the rows the administrator accepts are applied in one transaction. Export writes
/// the same columns, so export → edit → import round-trips. Headers may be Persian or English.
/// </summary>
public sealed class UserImportService(Db db, AccessService access, AuditService audit, SettingsService settings, SodService sod, SessionStore sessions)
{
    public const int MaxRows = 20_000;
    /// <summary>Columns an import file may have (a dozen known ones plus attributes).</summary>
    public const int MaxColumns = 500;
    /// <summary>Size of an import file: the row limit fits easily; larger files are refused before they are read.</summary>
    public const int MaxFileMb = 30;
    /// <summary>Unpacked size of an xlsx (its XML parts): a few-KB zip can otherwise unpack to gigabytes.</summary>
    private const long MaxXlsxUnpacked = 200L * 1024 * 1024;
    /// <summary>
    /// The body of a commit that sends the rows as JSON (API clients). JSON repeats every attribute's name on every row,
    /// so a valid file within <see cref="MaxFileMb"/> can make a far larger body: the page commits the file itself
    /// (<c>POST /import/file</c>), read again within the preview's bounds.
    /// </summary>
    public const long MaxCommitBytes = 64L * 1024 * 1024;
    /// <summary>A request that carries an import file: the file limit plus the form's own bytes.</summary>
    public const long MaxUploadBytes = MaxFileMb * 1024L * 1024L + 64 * 1024;
    /// <summary>Local groups one row may name (a cell of thousands is not read name by name).</summary>
    public const int MaxGroupsPerRow = 100;
    /// <summary>Messages listed per row (the last of them says how many more there are) …</summary>
    private const int MaxRowMessages = 5;
    /// <summary>… and in all: past it, a row lists only its first message (and how many more it has).</summary>
    private const int MaxMessages = 5_000;

    private static readonly (string Key, string Header, string[] Aliases)[] Columns =
    [
        ("username", "نام کاربری", ["username", "user", "samaccountname", "login", "نام کاربری"]),
        ("displayName", "نام نمایشی", ["displayname", "name", "fullname", "نام", "نام نمایشی", "نام و نام خانوادگی"]),
        ("email", "ایمیل", ["email", "mail", "ایمیل", "پست الکترونیک", "رایانامه"]),
        ("mobile", "موبایل", ["mobile", "phone", "cellphone", "موبایل", "تلفن همراه", "شماره همراه", "همراه"]),
        ("nationalCode", "کد ملی", ["nationalcode", "national_code", "nationalid", "کد ملی", "کدملی"]),
        ("employeeNo", "شماره پرسنلی", ["employeeno", "employee_no", "employeeid", "personnelno", "شماره پرسنلی", "کد پرسنلی"]),
        ("title", "سمت", ["title", "jobtitle", "سمت", "عنوان شغلی"]),
        ("orgUnit", "کد واحد", ["orgunit", "unit", "unitcode", "department", "واحد", "کد واحد", "واحد سازمانی"]),
        ("manager", "مدیر مستقیم", ["manager", "managerusername", "مدیر", "مدیر مستقیم"]),
        ("groups", "گروه‌ها", ["groups", "group", "گروه", "گروه‌ها", "گروه ها"]),
        ("status", "وضعیت", ["status", "state", "وضعیت"]),
        ("password", "گذرواژه", ["password", "گذرواژه", "رمز عبور"]),
    ];

    private static string HeaderKey(string h) => PersianText.Normalize(h).Replace(" ", "").Replace("_", "").Replace("-", "").Trim();

    // ------------------------------------------------------------------------------------------ parsing
    /// <summary>The file's header row and its non-empty rows (each with its row number in the file), at most one past <see cref="MaxRows"/>.</summary>
    private sealed record Table(string?[]? Headers, List<(int Row, string?[] Cells)> Rows);

    public static ApiException FileTooLarge() => ApiException.BadRequest($"حجم فایل ورود حداکثر {PersianText.FormatNumber(MaxFileMb)} مگابایت است.");

    private static ApiException TooManyColumns() =>
        ApiException.BadRequest($"فایل بیش از {PersianText.FormatNumber(MaxColumns)} ستون دارد؛ فقط ستون‌های لازم را نگه دارید.");

    public static List<ImportRowInput> Parse(Stream file, string fileName, CancellationToken ct = default)
    {
        if (file.CanSeek && file.Length - file.Position > MaxFileMb * 1024L * 1024L) throw FileTooLarge();
        var table = fileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) ? ReadXlsx(file, ct) : ReadCsv(file, ct);
        if (table.Headers is not { } headers) throw ApiException.BadRequest("فایل خالی است.");
        var map = new Dictionary<int, string>();
        var attrs = new Dictionary<int, string>();
        for (var i = 0; i < headers.Length; i++)
        {
            var h = headers[i]?.Trim() ?? "";
            if (h.Length == 0) continue;
            var lower = h.ToLowerInvariant();
            foreach (var prefix in new[] { "attr:", "attribute:", "ویژگی:" })
                if (lower.StartsWith(prefix)) { attrs[i] = h[prefix.Length..].Trim(); break; }
            if (attrs.ContainsKey(i)) continue;
            var key = HeaderKey(h);
            var col = Columns.FirstOrDefault(c => c.Aliases.Any(a => HeaderKey(a) == key));
            if (col.Key is not null && !map.ContainsValue(col.Key)) map[i] = col.Key;
        }
        if (!map.ContainsValue("username")) throw ApiException.BadRequest("ستون «نام کاربری» (username) در سطر اول فایل پیدا نشد.");
        // the attribute columns are checked once, by their names in the header, not once per row
        var badNames = attrs.Values.Where(n => !IdentityText.AttributeKeyPattern().IsMatch(n)).Distinct().ToList();
        if (badNames.Count > 0)
            throw ApiException.BadRequest((badNames.Count == 1 ? "نام ستون ویژگی " : "نام ستون‌های ویژگی ") + Quoted(badNames, "ستون") +
                                          " درست نیست: نام ویژگی باید با حرف لاتین شروع شود و فقط حرف، عدد و _ داشته باشد.");
        if (attrs.Values.Distinct().Count() > IdentityText.MaxAttributes)
            throw ApiException.BadRequest($"فایل بیش از {PersianText.FormatNumber(IdentityText.MaxAttributes)} ستون ویژگی دارد؛ هر کاربر بیش از این ویژگی ندارد.");
        if (table.Rows.Count > MaxRows) throw ApiException.BadRequest($"حداکثر {PersianText.FormatNumber(MaxRows)} سطر در هر بار.");
        var rows = new List<ImportRowInput>();
        foreach (var (row, cells) in table.Rows)
        {
            string? Get(string key) => map.FirstOrDefault(x => x.Value == key) is { Value: not null } m && m.Key < cells.Length ? IdentityText.Trim(cells[m.Key]) : null;
            JsonObject? a = null;
            foreach (var (i, name) in attrs)
                if (i < cells.Length && IdentityText.Trim(cells[i]) is { } v) (a ??= [])[name] = v;
            rows.Add(new ImportRowInput
            {
                Row = row, Username = Get("username"), DisplayName = Get("displayName"), Email = Get("email"), Mobile = Get("mobile"),
                NationalCode = Get("nationalCode"), EmployeeNo = Get("employeeNo"), Title = Get("title"), OrgUnit = Get("orgUnit"),
                Manager = Get("manager"), Groups = Get("groups"), Status = Get("status"), Password = Get("password"), Attributes = a,
            });
        }
        return rows;
    }

    /// <summary>The headers without the empty ones at the end; more than <see cref="MaxColumns"/> are refused.</summary>
    private static string?[] Headers(IReadOnlyList<string?> names)
    {
        var n = names.Count;
        while (n > 0 && string.IsNullOrWhiteSpace(names[n - 1])) n--;
        if (n > MaxColumns) throw TooManyColumns();
        return [.. names.Take(n)];
    }

    /// <summary>
    /// The first sheet (<see cref="XlsxSheetReader"/>: the cells' values, streamed, never the workbook's object model):
    /// its first row with a value as headers, then the rows with a value (empty ones skipped) up to one past the row
    /// limit, each cell up to the header's width. Only cells that exist are read, so a sparse sheet (a cell in the last
    /// row) costs no more than its cells; ranges the file declares (hyperlinks, array formulas …) are never expanded,
    /// and a formula gives the value Excel saved with it (the file's formulas are never calculated here).
    /// </summary>
    private static Table ReadXlsx(Stream file, CancellationToken ct)
    {
        if (!file.CanSeek)
        {
            // a zip is read from its end: keep a copy, but never more than the size limit
            var copy = new MemoryStream();
            var chunk = new byte[81920];
            int n;
            while ((n = file.Read(chunk)) > 0)
            {
                if (copy.Length + n > MaxFileMb * 1024L * 1024L) throw FileTooLarge();
                copy.Write(chunk, 0, n);
            }
            copy.Position = 0;
            file = copy;
        }
        var sheet = XlsxSheetReader.Read(file, new XlsxSheetReader.Options
        {
            MaxRows = MaxRows, MaxColumns = MaxColumns, MaxUnpackedBytes = MaxXlsxUnpacked,
            // as much text as a CSV within the size limit can hold
            MaxTextChars = MaxFileMb * 1024L * 1024L, TooManyColumns = TooManyColumns,
        }, ct);
        if (sheet.Headers is not { } head) return new Table(null, []);
        var headers = Headers([.. head.Select(CellText)]);
        var rows = new List<(int, string?[])>(sheet.Rows.Count);
        foreach (var (number, cells) in sheet.Rows)
        {
            var row = new string?[headers.Length];
            foreach (var (col, cell) in cells)
                if (col <= headers.Length) row[col - 1] = CellText(cell);
            if (row.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add((number, row));
        }
        return new Table(headers, rows);
    }

    /// <summary>A cell as the import reads it: text as is, numbers without grouping or exponent, dates as yyyy-MM-dd (and the time when there is one).</summary>
    private static string? CellText(XlsxSheetReader.Cell? cell) => cell switch
    {
        null => null,
        { Kind: XlsxSheetReader.Kind.Number } c => c.Number.ToString("0.##########", System.Globalization.CultureInfo.InvariantCulture),
        { Kind: XlsxSheetReader.Kind.Boolean } c => c.Boolean ? "TRUE" : "FALSE",
        { Kind: XlsxSheetReader.Kind.DateTime } c => c.DateTime.ToString(c.DateTime.TimeOfDay == TimeSpan.Zero ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss",
            System.Globalization.CultureInfo.InvariantCulture),
        { Kind: XlsxSheetReader.Kind.TimeSpan } c => $"{(int)c.TimeSpan.TotalHours:00}:{c.TimeSpan.Minutes:00}" + (c.TimeSpan.Seconds > 0 ? $":{c.TimeSpan.Seconds:00}" : ""),
        { } c => c.Text,
    };

    /// <summary>Reads characters from the first line already taken out of the reader, then from the reader; never more
    /// characters than the size limit has bytes (a stream of unknown length cannot grow one field without end).</summary>
    private sealed class CharSource(string head, TextReader rest)
    {
        private int _i;
        private long _read;
        public int Read()
        {
            var c = _i < head.Length ? head[_i++] : rest.Read();
            if (c >= 0 && ++_read > MaxFileMb * 1024L * 1024L) throw FileTooLarge();
            return c;
        }
        public int Peek() => _i < head.Length ? head[_i] : rest.Peek();
    }

    /// <summary>
    /// CSV (comma, semicolon or tab, as the first line suggests; UTF-8 or a byte order mark's encoding; quoted fields may
    /// hold delimiters and line breaks; CRLF, LF or CR between records), read as a stream: fields past any sensible
    /// header are dropped as they are read, empty records are skipped, and reading stops one row past the row limit.
    /// </summary>
    private static Table ReadCsv(Stream file, CancellationToken ct)
    {
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 64 * 1024, leaveOpen: true);
        var head = new StringBuilder();
        int ch;
        while (head.Length < 1 << 20 && (ch = reader.Read()) >= 0)
        {
            head.Append((char)ch);
            if (ch is '\n' or '\r') break;
        }
        var firstLine = head.ToString();
        var delimiter = new[] { ',', ';', '\t' }.OrderByDescending(d => firstLine.Count(c => c == d)).First();
        var source = new CharSource(firstLine, reader);

        string?[]? headers = null;
        var rows = new List<(int, string?[])>();
        var field = new StringBuilder();
        var record = new List<string?>();
        var quoted = false;
        var number = 0;
        // ends the current record; false once the row limit is passed (nothing more is read)
        bool Take()
        {
            record.Add(field.ToString());
            field.Clear();
            number++;
            if (headers is null) headers = Headers(record);
            else if (record.Any(x => !string.IsNullOrWhiteSpace(x)))
                rows.Add((number, [.. record.Take(headers.Length)]));
            record.Clear();
            if (number % 1024 == 0) ct.ThrowIfCancellationRequested();
            return rows.Count <= MaxRows;
        }
        while ((ch = source.Read()) >= 0)
        {
            var c = (char)ch;
            if (quoted)
            {
                if (c == '"' && source.Peek() == '"') { field.Append('"'); source.Read(); }
                else if (c == '"') quoted = false;
                else field.Append(c);
            }
            else if (c == '"' && field.Length == 0) quoted = true;
            else if (c == delimiter)
            {
                // a field past any sensible header row is never mapped: dropped as it is read
                if (record.Count <= MaxColumns) record.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\n' or '\r')
            {
                if (c == '\r' && source.Peek() == '\n') source.Read();
                if (!Take()) break;
            }
            else field.Append(c);
        }
        if (field.Length > 0 || record.Count > 0) Take();
        return new Table(headers, rows);
    }

    // ------------------------------------------------------------------------------------------ validation
    public sealed record RowResult(int Row, ImportRowInput Data, string Action, List<string> Errors, List<string> Warnings);

    private sealed class Lookup
    {
        public Dictionary<string, (Guid Id, string Source, Guid? UnitId)> Users { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, Guid> NationalCodes { get; } = [];
        public Dictionary<string, Guid> EmployeeNos { get; } = [];
        public Dictionary<string, Guid> UnitsByCode { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Units by normalized name: a name several units share lists them all (it names none of them).</summary>
        public Dictionary<string, List<Guid>> UnitsByName { get; } = [];
        public Dictionary<string, Guid> Groups { get; } = [];
    }

    private async Task<Lookup> LoadLookup(CancellationToken ct)
    {
        var l = new Lookup();
        foreach (var u in await db.Query<(Guid Id, string Username, string Source, string? NationalCode, string? EmployeeNo, Guid? UnitId)>(
                     "select id, username::text, source, national_code, employee_no, org_unit_id from iam.users where deleted_at is null", ct: ct))
        {
            l.Users[u.Username] = (u.Id, u.Source, u.UnitId);
            if (u.NationalCode is not null) l.NationalCodes[u.NationalCode] = u.Id;
            if (u.EmployeeNo is not null) l.EmployeeNos[u.EmployeeNo] = u.Id;
        }
        foreach (var o in await db.Query<(Guid Id, string Name, string? Code)>("select id, name, code from iam.org_units where deleted_at is null", ct: ct))
        {
            if (o.Code is not null) l.UnitsByCode[o.Code] = o.Id;
            var name = PersianText.Normalize(o.Name);
            if (l.UnitsByName.TryGetValue(name, out var same)) same.Add(o.Id);
            else l.UnitsByName[name] = [o.Id];
        }
        foreach (var g in await db.Query<(Guid Id, string Name)>("select id, name from iam.groups where deleted_at is null and kind = 'local'", ct: ct))
            l.Groups[PersianText.Normalize(g.Name)] = g.Id;
        return l;
    }

    private static readonly char[] ListSeparators = [',', '،', ';', '|'];

    private static string[] SplitList(string? s) =>
        string.IsNullOrWhiteSpace(s) ? [] : s.Split(ListSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The group names of a row: at most one past <see cref="MaxGroupsPerRow"/> (the rest of a longer list is not split).</summary>
    private static string[] GroupNames(string? s) =>
        string.IsNullOrWhiteSpace(s) ? [] : s.Split(ListSeparators, MaxGroupsPerRow + 1, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>«a»، «b»، «c» and how many more <paramref name="noun"/>s: a message that stays short whatever the file holds.</summary>
    private static string Quoted(IReadOnlyList<string> names, string noun)
    {
        const int shown = 3;
        var quoted = string.Join("، ", names.Take(shown).Select(n => $"«{(n.Length > 60 ? n[..60] + "…" : n)}»"));
        return names.Count <= shown ? quoted : $"{quoted} و {PersianText.FormatNumber(names.Count - shown)} {noun} دیگر";
    }

    /// <summary>
    /// The messages of the preview and the commit stay proportionate to the file: at most <see cref="MaxRowMessages"/>
    /// per row (the last says how many more), and once <see cref="MaxMessages"/> are listed, one per row.
    /// </summary>
    private static void Compact(List<RowResult> results)
    {
        var listed = 0;
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            var cap = listed >= MaxMessages ? 1 : MaxRowMessages - 1;
            if (r.Errors.Count > cap + 1)
                results[i] = r = r with { Errors = [.. r.Errors.Take(cap), $"و {PersianText.FormatNumber(r.Errors.Count - cap)} خطای دیگر."] };
            listed += r.Errors.Count;
        }
    }

    private static string? NormalizeStatus(string? s) => s is null ? null : PersianText.Normalize(s).Trim() switch
    {
        "active" or "فعال" or "1" or "true" => "active",
        "disabled" or "inactive" or "غیرفعال" or "غیر فعال" or "0" or "false" => "disabled",
        _ => "?",
    };

    private async Task<List<RowResult>> Validate(List<ImportRowInput> rows, string mode, CancellationToken ct)
    {
        var lookup = await LoadLookup(ct);
        var security = await settings.Get<SecuritySettings>(ct);
        var inFile = rows.Where(r => r.Username is not null).GroupBy(r => r.Username!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Row, StringComparer.OrdinalIgnoreCase);
        var seenNc = new Dictionary<string, int>();
        var seenEmp = new Dictionary<string, int>();
        var result = new List<RowResult>();
        foreach (var r in rows)
        {
            var errors = new List<string>();
            var warnings = new List<string>();
            var exists = r.Username is not null && lookup.Users.TryGetValue(r.Username, out _);
            var update = exists && mode == "upsert";
            var self = r.Username is not null && lookup.Users.TryGetValue(r.Username, out var me) ? me.Id : (Guid?)null;
            if (exists && mode != "upsert") errors.Add("این نام کاربری وجود دارد.");
            if (r.Username is not null && inFile[r.Username] != r.Row) errors.Add($"این نام کاربری در سطر {PersianText.ToPersianDigits(inFile[r.Username].ToString())} هم آمده است.");
            {
                var errs = UserService.Validate(new UserInput
                {
                    Username = r.Username, DisplayName = r.DisplayName ?? (update ? "x" : null), Email = r.Email, Mobile = r.Mobile,
                    NationalCode = r.NationalCode, EmployeeNo = r.EmployeeNo, Title = r.Title,
                    Attributes = r.Attributes,
                }, out var p);
                errors.AddRange(errs.Values.SelectMany(x => x));
                if (p.NationalCode is { } nc)
                {
                    if (lookup.NationalCodes.TryGetValue(nc, out var other) && other != self) errors.Add("این کد ملی برای کاربر دیگری ثبت شده است.");
                    if (seenNc.TryGetValue(nc, out var prev)) errors.Add($"کد ملی تکراری (سطر {PersianText.ToPersianDigits(prev.ToString())}).");
                    else seenNc[nc] = r.Row;
                }
                if (p.EmployeeNo is { } emp)
                {
                    if (lookup.EmployeeNos.TryGetValue(emp, out var other) && other != self) errors.Add("این شمارهٔ پرسنلی برای کاربر دیگری ثبت شده است.");
                    if (seenEmp.TryGetValue(emp, out var prev)) errors.Add($"شمارهٔ پرسنلی تکراری (سطر {PersianText.ToPersianDigits(prev.ToString())}).");
                    else seenEmp[emp] = r.Row;
                }
            }
            if (r.OrgUnit is { } unit && !lookup.UnitsByCode.ContainsKey(unit))
            {
                if (!lookup.UnitsByName.TryGetValue(PersianText.Normalize(unit), out var named)) errors.Add($"واحد «{unit}» پیدا نشد (کد یا نام واحد).");
                else if (named.Count > 1 && !(update && lookup.Users[r.Username!].UnitId is { } now && named.Contains(now)))
                    errors.Add($"نام «{unit}» از آنِ {PersianText.FormatNumber(named.Count)} واحد است؛ به‌جای نام، کد واحد را بنویسید.");
            }
            if (r.Manager is { } mgr)
            {
                if (string.Equals(mgr, r.Username, StringComparison.OrdinalIgnoreCase)) errors.Add("کاربر نمی‌تواند مدیر خودش باشد.");
                else if (!lookup.Users.ContainsKey(mgr) && !inFile.ContainsKey(mgr)) errors.Add($"مدیر «{mgr}» پیدا نشد.");
            }
            var groups = GroupNames(r.Groups);
            if (groups.Length > MaxGroupsPerRow) errors.Add($"بیش از {PersianText.FormatNumber(MaxGroupsPerRow)} گروه در یک سطر آمده است.");
            else if (groups.Where(g => !lookup.Groups.ContainsKey(PersianText.Normalize(g))).Distinct().ToList() is { Count: > 0 } missing)
                errors.Add(missing.Count == 1 ? $"گروه محلی «{missing[0]}» پیدا نشد." : $"گروه‌های محلی {Quoted(missing, "گروه")} پیدا نشدند.");
            if (NormalizeStatus(r.Status) == "?") errors.Add("وضعیت باید «فعال» یا «غیرفعال» باشد.");
            if (r.Password is { } pwd)
            {
                errors.AddRange(PasswordPolicy.Check(pwd, security, r.Username));
                if (update) warnings.Add("گذرواژهٔ کاربر موجود تغییر نمی‌کند.");
            }
            if (r.Attributes?.ContainsKey("department") == true) warnings.Add("ویژگی department را دامنه تعیین می‌کند و از فایل خوانده نمی‌شود.");
            if (update && lookup.Users[r.Username!].Source == "ldap") warnings.Add("حساب دامنه است؛ همگام‌سازی بعدی ممکن است مقادیر را بازنویسی کند.");
            result.Add(new RowResult(r.Row, r, errors.Count > 0 ? "error" : update ? "update" : "create", errors, warnings));
        }
        return result;
    }

    private sealed class CurrentUser
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string? DisplayName { get; set; }
        public string? Email { get; set; }
        public string? Mobile { get; set; }
        public string? NationalCode { get; set; }
        public string? EmployeeNo { get; set; }
        public string? Title { get; set; }
        public Guid? OrgUnitId { get; set; }
        public Guid? ManagerId { get; set; }
        public string Status { get; set; } = "";
        public JsonObject? Attributes { get; set; }
    }

    private const string CurrentSql = """
        select id, username::text as username, display_name, email::text as email, mobile, national_code, employee_no, title, org_unit_id, manager_id, status, attributes
        from iam.users where id = any(@ids)
        """;

    /// <summary>The unit a row names: by its code, or by a name only one unit has — a name several units share names the
    /// unit the user is in already when it is one of them (an export writes a unit without a code by its name), and no
    /// other (<see cref="Validate"/> refuses the row).</summary>
    private static Guid? UnitOf(ImportRowInput d, Lookup lookup)
    {
        if (d.OrgUnit is null) return null;
        if (lookup.UnitsByCode.TryGetValue(d.OrgUnit, out var byCode)) return byCode;
        var named = lookup.UnitsByName.GetValueOrDefault(PersianText.Normalize(d.OrgUnit)) ?? [];
        if (named.Count == 1) return named[0];
        if (d.Username is { } u && lookup.Users.TryGetValue(u, out var user) && user.UnitId is { } now && named.Contains(now)) return now;
        // the units changed since the rows were checked
        throw ApiException.Conflict($"واحد «{d.OrgUnit}» دیگر به یک واحد نمی‌رسد؛ پیش‌نمایش را دوباره بگیرید.");
    }

    /// <summary>An attribute as one cell (export): a list as its items joined by «، », a number or yes/no as JSON writes
    /// it, text as is; <see cref="FromCell"/> reads it back.</summary>
    internal static string? AttributeText(JsonNode? v) => v switch
    {
        null => null,
        JsonArray a => string.Join("، ", a.Select(Core.Conditions.ConditionEvaluator.Str)),
        _ => Core.Conditions.ConditionEvaluator.Str(v),
    };

    /// <summary>
    /// A cell's text as the person's attribute, given the value stored for it: unchanged text keeps the stored value
    /// (export → import round-trips); otherwise the text takes the stored value's type when it reads as one (a number,
    /// Persian digits too; yes/no; a list split at «،» or «,»), and stays text otherwise or for a new attribute.
    /// </summary>
    internal static JsonNode? FromCell(JsonNode? cell, JsonNode? stored)
    {
        if (cell is not JsonValue cv || cv.GetValueKind() != System.Text.Json.JsonValueKind.String) return cell?.DeepClone();
        var text = cv.GetValue<string>();
        if (stored is null) return JsonValue.Create(text);
        if (AttributeText(stored) == text) return stored.DeepClone();
        static JsonNode Typed(string s, JsonNode? like)
        {
            var kind = (like as JsonValue)?.GetValueKind();
            if (kind == System.Text.Json.JsonValueKind.Number
                && decimal.TryParse(PersianText.ToLatinDigits(s.Trim()).Replace('٫', '.'), System.Globalization.NumberStyles.Number,
                    System.Globalization.CultureInfo.InvariantCulture, out var n))
                return JsonValue.Create(n);
            if (kind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                switch (PersianText.Normalize(s.Trim()).ToLowerInvariant())
                {
                    case "true" or "بله" or "1": return JsonValue.Create(true);
                    case "false" or "خیر" or "0": return JsonValue.Create(false);
                }
            return JsonValue.Create(s);
        }
        return stored is JsonArray a
            ? new JsonArray([.. SplitList(text).Select(x => Typed(x, a.FirstOrDefault()))])
            : Typed(text, stored);
    }

    /// <summary>
    /// The attributes a row leaves the person with: the file's over the stored ones (typed as stored), profile fields
    /// mirrored. The department stays what the directory recorded (<see cref="UserService.Department"/>), as on the user
    /// form: a file that rewrote it would move where the guards place a directory administrator, not where the directory does.
    /// </summary>
    private static JsonObject AttributesAfter(ImportRowInput d, UserProfile p, CurrentUser? cur)
    {
        if (cur is null) return UserService.MergeAttributes(d.Attributes?.DeepClone().AsObject(), p);
        var merged = cur.Attributes?.DeepClone().AsObject() ?? new JsonObject();
        if (d.Attributes is not null) foreach (var (k, v) in d.Attributes) merged[k] = FromCell(v, cur.Attributes?[k]);
        var profile = p with { Title = d.Title is null ? cur.Title : p.Title, EmployeeNo = d.EmployeeNo is null ? cur.EmployeeNo : p.EmployeeNo };
        return UserService.MergeAttributes(merged, profile, UserService.Department(cur.Attributes));
    }

    /// <summary>
    /// The rules of the user and group pages, row by row: no changes to an account with more global rights than the
    /// importing person (DemandContains), group memberships only with "manage groups" or as the group's owner, and no
    /// group, unit or attribute that brings global rights the person does not hold (DemandGrantable). Rows that break
    /// them become errors, in the preview and again at commit.
    /// </summary>
    private async Task Authorize(UserContext who, List<RowResult> results, Lookup lookup, CancellationToken ct)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        var global = await access.Global(who, ct);
        var manageGroups = global.Has(Perm.ManageGroups);
        var owned = (await db.Query<Guid>("select group_id from iam.group_owners where user_id = @u", new { u = who.Id }, ct)).ToHashSet();
        var ids = results.Where(r => r.Action == "update").Select(r => lookup.Users[r.Data.Username!].Id).ToArray();
        var current = (await db.Query<CurrentUser>(CurrentSql, new { ids }, ct)).ToDictionary(x => x.Id);
        var carried = new Dictionary<Guid, Perm>();
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if (r.Action is not ("create" or "update")) continue;
            var d = r.Data;
            var errors = new List<string>();
            CurrentUser? cur = r.Action == "update" ? current[lookup.Users[d.Username!].Id] : null;
            // the importing person's own row: nothing they do not hold already, on any securable (as on the user and group pages)
            var self = cur is not null && cur.Id == who.User?.Id;
            if (cur is not null)
                try { await access.DemandContains(who, cur.Id, ct); }
                catch (ApiException e) { errors.Add(e.Message); }
            foreach (var g in GroupNames(d.Groups))
            {
                var gid = lookup.Groups[PersianText.Normalize(g)];
                if (!manageGroups && !owned.Contains(gid)) errors.Add($"افزودن به گروه «{g}» دسترسی مدیریت گروه‌ها یا مالکیت آن گروه را می‌خواهد.");
                if (!carried.TryGetValue(gid, out var c)) carried[gid] = c = await access.GlobalCarriedBy("group", gid, ct);
                if ((c & ~global) != Perm.None) errors.Add($"گروه «{g}» دسترسی‌هایی سامانه‌ای می‌دهد که خودتان ندارید.");
                else if (self)
                    try { await access.DemandGrantable(who, "group", gid, ct, self: true); }
                    catch (ApiException e) { errors.Add(e.Message); }
            }
            // the unit, title and attributes the row leaves: unit grants, dynamic groups and conditions
            UserService.Validate(new UserInput
            {
                Username = d.Username, DisplayName = d.DisplayName ?? "x", Email = d.Email, Mobile = d.Mobile, NationalCode = d.NationalCode,
                EmployeeNo = d.EmployeeNo, Title = d.Title,
            }, out var p);
            var before = cur is null ? new PrincipalSet() : await access.Principals(cur.Id, ct);
            Guid? manager = d.Manager is { } mgr && lookup.Users.TryGetValue(mgr, out var m) ? m.Id : cur?.ManagerId;
            var after = await access.WithProfile(before, cur?.Username ?? p.Username, d.Title is null && cur is not null ? cur.Title : p.Title,
                d.EmployeeNo is null && cur is not null ? cur.EmployeeNo : p.EmployeeNo, manager, UnitOf(d, lookup) ?? cur?.OrgUnitId, AttributesAfter(d, p, cur), ct);
            if (((await access.GlobalChangedByProfile(before, after, ct)) & ~global) != Perm.None)
                errors.Add("واحد، سمت یا ویژگی‌های این سطر دسترسی‌هایی سامانه‌ای می‌دهد که خودتان ندارید.");
            else if (self)
                try { await access.DemandGrantable(who, await access.ChangedByProfile(before, after, everywhere: true, ct), self: true, ct); }
                catch (ApiException e) { errors.Add(e.Message); }
            if (errors.Count > 0) results[i] = r with { Action = "error", Errors = [.. r.Errors, .. errors] };
        }
    }

    public async Task<object> Preview(UserContext who, List<ImportRowInput> rows, string mode, CancellationToken ct)
    {
        var results = await Validate(rows, mode, ct);
        await Authorize(who, results, await LoadLookup(ct), ct);
        Compact(results);
        return new
        {
            rows = results,
            summary = new
            {
                total = results.Count,
                create = results.Count(r => r.Action == "create"),
                update = results.Count(r => r.Action == "update"),
                errors = results.Count(r => r.Action == "error"),
            },
        };
    }

    // ------------------------------------------------------------------------------------------ commit
    public async Task<object> Commit(UserContext who, ImportCommitInput input, CancellationToken ct)
    {
        var mode = input.Mode == "upsert" ? "upsert" : "create";
        var source = input.Source == "ldap" ? "ldap" : "local";
        var rows = input.Rows ?? [];
        if (rows.Count == 0) throw ApiException.BadRequest("سطری برای ورود نیست.");
        if (rows.Count > MaxRows) throw ApiException.BadRequest("تعداد سطرها بیش از حد است.");
        var results = await Validate(rows, mode, ct);
        var lookup = await LoadLookup(ct);
        await Authorize(who, results, lookup, ct);
        var ok = results.Where(r => r.Action != "error").ToList();
        var security = await settings.Get<SecuritySettings>(ct);

        // passwords: hashing is deliberately slow, so it runs in parallel before the transaction
        var passwords = new Dictionary<int, (string? Plain, string Hash, bool Generated)>();
        var toHash = ok.Where(r => r.Action == "create" && source == "local" && (r.Data.Password is not null || input.GeneratePasswords))
            .Select(r => (r.Row, Plain: r.Data.Password ?? IdentityText.TemporaryPassword(security, r.Data.Username), Generated: r.Data.Password is null)).ToList();
        // on the password threads, a few at a time (never on the request's threads: sign-ins go on meanwhile)
        var hashed = new System.Collections.Concurrent.ConcurrentDictionary<int, string>();
        foreach (var chunk in toHash.Chunk(Math.Max(1, Environment.ProcessorCount)))
            await Task.WhenAll(chunk.Select(async x => hashed[x.Row] = await PasswordHasher.HashAsync(x.Plain, ct)));
        foreach (var x in toHash) passwords[x.Row] = (x.Generated ? x.Plain : null, hashed[x.Row], x.Generated);

        int created = 0, updated = 0;
        var touched = new List<Guid>();
        await db.Tx(async (c, tx) =>
        {
            var ids = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in ok)
            {
                var d = r.Data;
                UserService.Validate(new UserInput
                {
                    Username = d.Username, DisplayName = d.DisplayName ?? "x", Email = d.Email, Mobile = d.Mobile, NationalCode = d.NationalCode,
                    EmployeeNo = d.EmployeeNo, Title = d.Title,
                }, out var p);
                var unit = UnitOf(d, lookup);
                var status = NormalizeStatus(d.Status);
                var attrs = d.Attributes?.DeepClone().AsObject();
                if (r.Action == "create")
                {
                    var id = Guid.CreateVersion7();
                    string? hash = passwords.TryGetValue(r.Row, out var pw) ? pw.Hash : null;
                    await c.ExecuteAsync(tx.Cmd("""
                        insert into iam.users (id, username, display_name, email, mobile, national_code, employee_no, title, org_unit_id, source,
                          password_hash, password_changed_at, must_change_password, status, attributes, created_by, status_changed_at)
                        values (@id, @Username, @DisplayName, @Email, @Mobile, @NationalCode, @EmployeeNo, @Title, @unit, @source,
                          @hash, case when @hash is null then null else now() end, @mustChange, @status, @attrs, @by, now())
                        """, new
                    {
                        id, p.Username, DisplayName = PersianText.Clean(d.DisplayName), p.Email, p.Mobile, p.NationalCode, p.EmployeeNo, p.Title, unit, source,
                        hash, mustChange = hash is not null, status = status ?? "active",
                        attrs = new Jsonb(UserService.MergeAttributes(attrs, p)), by = who.User?.Id,
                    }, ct));
                    await audit.Log(who, "user.created", "user", id.ToString(), new { p.Username, source, via = "import", row = r.Row }, tx: tx, ct: ct);
                    ids[p.Username] = id;
                    created++;
                    touched.Add(id);
                }
                else
                {
                    var id = lookup.Users[d.Username!].Id;
                    var cur = await c.QueryFirstAsync<CurrentUser>(tx.Cmd(CurrentSql + " for update", new { ids = new[] { id } }, ct));
                    var newAttrs = AttributesAfter(d, p, cur);
                    var changed = new List<string>();
                    if (d.DisplayName is not null && PersianText.Clean(d.DisplayName) != cur.DisplayName) changed.Add("displayName");
                    if (d.Email is not null && p.Email != cur.Email) changed.Add("email");
                    if (d.Mobile is not null && p.Mobile != cur.Mobile) changed.Add("mobile");
                    if (d.NationalCode is not null && p.NationalCode != cur.NationalCode) changed.Add("nationalCode");
                    if (d.EmployeeNo is not null && p.EmployeeNo != cur.EmployeeNo) changed.Add("employeeNo");
                    if (d.Title is not null && p.Title != cur.Title) changed.Add("title");
                    if (unit is not null && unit != cur.OrgUnitId) changed.Add("orgUnitId");
                    if (status is not null && status != cur.Status) changed.Add("status");
                    if (!JsonNode.DeepEquals(cur.Attributes ?? new JsonObject(), newAttrs)) changed.Add("attributes");
                    await c.ExecuteAsync(tx.Cmd("""
                        update iam.users set display_name = coalesce(@DisplayName, display_name), email = coalesce(@Email, email), mobile = coalesce(@Mobile, mobile),
                          national_code = coalesce(@NationalCode, national_code), employee_no = coalesce(@EmployeeNo, employee_no), title = coalesce(@Title, title),
                          org_unit_id = coalesce(@unit, org_unit_id), status = coalesce(@status, status), attributes = @attrs, updated_at = now(),
                          status_changed_at = case when @status is not null and @status <> status then now() else status_changed_at end
                        where id = @id
                        """, new
                    {
                        id, DisplayName = d.DisplayName is null ? null : PersianText.Clean(d.DisplayName), Email = d.Email is null ? null : p.Email,
                        Mobile = d.Mobile is null ? null : p.Mobile, NationalCode = d.NationalCode is null ? null : p.NationalCode,
                        EmployeeNo = d.EmployeeNo is null ? null : p.EmployeeNo, Title = d.Title is null ? null : p.Title, unit, status,
                        attrs = new Jsonb(newAttrs),
                    }, ct));
                    // what a session carries (an account disabled here also loses its sessions: iam.users_end_sessions)
                    if (changed.Contains("status") || changed.Contains("displayName") || changed.Contains("orgUnitId")) sessions.Forget(id);
                    await audit.Log(who, "user.updated", "user", id.ToString(), new
                    {
                        via = "import", row = r.Row, changed,
                        orgUnit = changed.Contains("orgUnitId") ? new { from = cur.OrgUnitId, to = unit } : null,
                        status = changed.Contains("status") ? new { from = cur.Status, to = status } : null,
                        attributes = changed.Contains("attributes") ? new { from = cur.Attributes, to = newAttrs } : null,
                    }, tx: tx, ct: ct);
                    ids[d.Username!] = id;
                    updated++;
                    touched.Add(id);
                }
            }
            // second pass: managers (may be in the same file) and group memberships
            var added = new Dictionary<Guid, (string Name, List<Guid> Users)>();
            foreach (var r in ok)
            {
                var id = ids[r.Data.Username!];
                if (r.Data.Manager is { } mgr)
                {
                    var mid = ids.TryGetValue(mgr, out var inFile) ? inFile : lookup.Users[mgr].Id;
                    await c.ExecuteAsync(tx.Cmd("update iam.users set manager_id = @mid where id = @id", new { id, mid }, ct));
                }
                foreach (var g in GroupNames(r.Data.Groups))
                {
                    var gid = lookup.Groups[PersianText.Normalize(g)];
                    await sod.Enforce(who, id, "group", gid, tx, ct);
                    var n = await c.ExecuteAsync(tx.Cmd("""
                        insert into iam.group_members (group_id, user_id, added_by, source) values (@gid, @id, @by, 'manual') on conflict do nothing
                        """, new { gid, id, by = who.User?.Id }, ct));
                    if (n == 0) continue;
                    if (!added.TryGetValue(gid, out var a)) added[gid] = a = (g, []);
                    a.Users.Add(id);
                }
            }
            // memberships are grants: audited per group like those added on the group page
            foreach (var (gid, (name, users)) in added)
                await audit.Log(who, "group.members_added", "group", gid.ToString(), new { group = name, users, via = "import" }, tx: tx, ct: ct);
            await audit.Log(who, "user.imported", "user", null, new { created, updated, rejected = results.Count - ok.Count, mode, source }, tx: tx, ct: ct);
        }, ct);
        foreach (var id in touched) access.InvalidatePrincipals(id);
        Compact(results);
        return new
        {
            created,
            updated,
            rejected = results.Where(r => r.Action == "error").Select(r => new { r.Row, r.Data.Username, r.Errors }),
            passwords = passwords.Where(p => p.Value.Generated).Select(p => new { row = p.Key, username = ok.First(r => r.Row == p.Key).Data.Username, password = p.Value.Plain }),
        };
    }

    // ------------------------------------------------------------------------------------------ export
    public async Task<(byte[] Content, string ContentType, string FileName)> Export(string format, string? q, string? status, Guid? orgUnitId, bool subtree, CancellationToken ct)
    {
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        status = IdentityText.Trim(status); // an empty filter (?status=) is no filter, not "status = ''"
        var rows = (await db.Query<ExportRow>("""
            select u.username::text as username, u.display_name, u.email::text as email, u.mobile, u.national_code, u.employee_no, u.title,
                   coalesce(ou.code, ou.name) as org_unit, m.username::text as manager, u.status, u.source, u.attributes,
                   (select string_agg(g.name, '، ' order by g.name) from iam.group_members gm join iam.groups g on g.id = gm.group_id and g.deleted_at is null and g.kind = 'local'
                    where gm.user_id = u.id and gm.source = 'manual') as groups, u.last_login_at, u.created_at
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id left join iam.users m on m.id = u.manager_id
            where u.deleted_at is null and not u.is_service
              and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text || ' ' || coalesce(u.employee_no, '')) like @term)
              and (@status::text is null or u.status = @status)
              and (@unit::uuid is null or u.org_unit_id = @unit or (@subtree and @unit = any(ou.path)))
            order by u.display_name limit 100000
            """, new { term, status, unit = orgUnitId, subtree }, ct)).ToList();
        var attrKeys = rows.SelectMany(r => (r.Attributes ?? new JsonObject()).Select(kv => kv.Key)).Where(k => !UserService.ProfileAttributes.Contains(k)).Distinct().OrderBy(k => k).ToList();
        string[] headers = [.. Columns.Where(c => c.Key != "password").Select(c => c.Header), .. attrKeys.Select(k => "ویژگی:" + k), "منبع", "آخرین ورود"];
        IEnumerable<string?[]> Data() => rows.Select(r => new string?[]
        {
            r.Username, r.DisplayName, r.Email, r.Mobile, r.NationalCode, r.EmployeeNo, r.Title, r.OrgUnit, r.Manager, r.Groups,
            r.Status == "active" ? "فعال" : "غیرفعال",
        }.Concat(attrKeys.Select(k => AttributeText(r.Attributes?[k])))
         .Concat([r.Source == "ldap" ? "Active Directory" : "محلی", r.LastLoginAt is { } l ? Jalali.Format(l, true) : null]).ToArray());
        var stamp = Jalali.Format(DateTime.UtcNow).Replace("/", "");
        if (format == "csv")
        {
            var sb = new StringBuilder();
            static string Esc(string? s) => s is null ? "" : s.Contains(',') || s.Contains('"') || s.Contains('\n') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
            sb.AppendLine(string.Join(',', headers.Select(Esc)));
            foreach (var row in Data()) sb.AppendLine(string.Join(',', row.Select(Esc)));
            return ([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())], "text/csv; charset=utf-8", $"users-{stamp}.csv");
        }
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("کاربران");
        ws.RightToLeft = true;
        for (var i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        ws.Row(1).Style.Font.Bold = true;
        var rowNo = 2;
        foreach (var row in Data())
        {
            for (var i = 0; i < row.Length; i++)
            {
                var cell = ws.Cell(rowNo, i + 1);
                cell.Value = row[i] ?? "";
                cell.Style.NumberFormat.Format = "@"; // codes stay text (leading zeros of national codes)
            }
            rowNo++;
        }
        ws.Columns().AdjustToContents(1, Math.Min(rowNo, 200));
        ws.SheetView.FreezeRows(1);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return (ms.ToArray(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"users-{stamp}.xlsx");
    }

    private sealed class ExportRow
    {
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Email { get; set; }
        public string? Mobile { get; set; }
        public string? NationalCode { get; set; }
        public string? EmployeeNo { get; set; }
        public string? Title { get; set; }
        public string? OrgUnit { get; set; }
        public string? Manager { get; set; }
        public string Status { get; set; } = "";
        public string Source { get; set; } = "";
        public JsonObject? Attributes { get; set; }
        public string? Groups { get; set; }
        public DateTime? LastLoginAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public static byte[] Template()
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("کاربران");
        ws.RightToLeft = true;
        var headers = Columns.Select(c => c.Header).Append("ویژگی:branch_code").ToArray();
        for (var i = 0; i < headers.Length; i++) ws.Cell(1, i + 1).Value = headers[i];
        string[] sample = ["a.rezaei", "علی رضایی", "a.rezaei@bank.local", "09121234567", "0012345679", "12345", "کارشناس اعتبارات", "B101", "", "کارشناسان اعتبارات", "فعال", "", "101"];
        for (var i = 0; i < sample.Length; i++) { ws.Cell(2, i + 1).Value = sample[i]; ws.Cell(2, i + 1).Style.NumberFormat.Format = "@"; }
        ws.Row(1).Style.Font.Bold = true;
        ws.Columns().AdjustToContents();
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------------------------------ endpoints
    /// <summary>The rows of the import file a form upload carries (.xlsx or .csv, within <see cref="MaxFileMb"/>).</summary>
    private static async Task<List<ImportRowInput>> UploadedRows(HttpRequest req, CancellationToken ct)
    {
        if (!req.HasFormContentType) throw ApiException.BadRequest("فایل ارسال نشده است.");
        var form = await req.ReadFormAsync(ct);
        var file = form.Files.FirstOrDefault() ?? throw ApiException.BadRequest("فایل ارسال نشده است.");
        if (!file.FileName.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase) && !file.FileName.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest("فقط فایل اکسل (.xlsx) یا CSV پذیرفته می‌شود.");
        if (file.Length > MaxFileMb * 1024L * 1024L) throw FileTooLarge();
        await using var s = file.OpenReadStream();
        var buffer = new MemoryStream();
        await s.CopyToAsync(buffer, ct);
        buffer.Position = 0;
        try { return Parse(buffer, file.FileName, ct); }
        catch (Exception e) when (e is not (ApiException or OperationCanceledException))
        {
            throw ApiException.BadRequest("فایل خوانده نشد؛ قالب آن را بررسی کنید.");
        }
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/users", "identity");
        // the server stops reading past the file limit (plus the form's own bytes) instead of buffering up to its general upload limit
        g.MapPost("/import/preview", async (HttpRequest req, string? mode, UserContext who, AccessService access, UserImportService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            return Results.Ok(await svc.Preview(who, await UploadedRows(req, ct), mode == "upsert" ? "upsert" : "create", ct));
        }).DisableAntiforgery().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxUploadBytes));
        // the page's commit: the file the preview read, read again within the same bounds (its rows as JSON can be far larger)
        g.MapPost("/import/file", async (HttpRequest req, string? mode, string? source, bool? generatePasswords, UserContext who, AccessService access,
            UserImportService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            return Results.Ok(await svc.Commit(who, new ImportCommitInput(await UploadedRows(req, ct), mode, generatePasswords == true, source), ct));
        }).DisableAntiforgery().WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxUploadBytes));
        // the rows as JSON (API clients)
        g.MapPost("/import", async (ImportCommitInput input, UserContext who, AccessService access, UserImportService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            return Results.Ok(await svc.Commit(who, input, ct));
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(MaxCommitBytes));
        g.MapGet("/import/template", async (UserContext who, AccessService access, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            return Results.File(Template(), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "users-template.xlsx");
        });
        g.MapGet("/export", async (string? format, string? q, string? status, Guid? orgUnitId, bool? subtree, UserContext who, AccessService access,
            UserImportService svc, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            var (content, type, name) = await svc.Export(format == "csv" ? "csv" : "xlsx", q, status, orgUnitId, subtree == true, ct);
            await audit.Log(who, "user.exported", "user", null, new { format, q, status, orgUnitId }, ct: ct);
            return Results.File(content, type, name);
        });
    }
}
