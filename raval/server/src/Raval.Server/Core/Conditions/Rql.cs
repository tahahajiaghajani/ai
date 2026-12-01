using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Core.Conditions;

/// <summary>An option of a choice field (value stored, label shown).</summary>
public sealed record RqlOption(string Value, string Label);

/// <summary>
/// A field RQL may name: its key, Persian label, type (a form field type — text, number, currency, date, datetime,
/// select, multiselect, checkbox, user, users, group, orgUnit … — or a system field such as <c>$status</c>), static
/// options, and whether the person may filter and sort on it (sensitive fields without ViewSensitive, hidden fields).
/// Sensitive fields are never described to a model (natural-language translation).
/// </summary>
public sealed record RqlField(string Key, string Label, string Type, IReadOnlyList<RqlOption>? Options = null, bool Filterable = true, bool Sensitive = false);

/// <summary>A Persian error message with its position in the text (UTF-16 offsets, end exclusive).</summary>
public sealed record RqlError(string Message, int Start, int End);

/// <summary>One ORDER BY key: a field key and "asc" | "desc".</summary>
public sealed record RqlSort(string Field, string Dir);

/// <summary>A person, group or unit written by name (kind user | group | unit) that the server resolves to an id.</summary>
public sealed record RqlName(string Kind, string Text, int Start, int End);

/// <summary>The outcome of <see cref="Rql.Parse"/>: the condition (null when empty or when there are errors), the sort and the errors.</summary>
public sealed class RqlResult
{
    public JsonNode? Condition { get; init; }
    public List<RqlSort> Sort { get; init; } = [];
    public List<RqlError> Errors { get; init; } = [];
    /// <summary>Principal values written by name (not by id), resolved on the server through <see cref="RqlOptions.ResolveName"/>.</summary>
    public List<RqlName> Names { get; init; } = [];
    /// <summary>The text used Persian keywords (و، یا، در …): the formatter answers in kind.</summary>
    public bool Persian { get; init; }
    /// <summary>Names the server resolved: "kind:id" → the name as written (for <see cref="RqlFormatOptions.NameOf"/>).</summary>
    public IReadOnlyDictionary<string, string> Resolved { get; init; } = new Dictionary<string, string>();
    public bool Ok => Errors.Count == 0;
}

public sealed class RqlOptions
{
    /// <summary>"Now" for relative dates and date functions (Jalali calendar, Tehran time).</summary>
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
    /// <summary>(kind user|group|unit, text) → (id, null) or (null, Persian error). Without it names stay as written.</summary>
    public Func<string, string, (string? Id, string? Error)>? ResolveName { get; init; }
}

public sealed class RqlFormatOptions
{
    /// <summary>Persian keywords (و، یا، نه، در، خالی است، مرتب بر اساس …) instead of English ones.</summary>
    public bool Persian { get; init; }
    /// <summary>Field keys instead of labels.</summary>
    public bool UseKeys { get; init; }
    /// <summary>(kind user|group|unit, id) → the name to write, or null to write the id.</summary>
    public Func<string, string, string?>? NameOf { get; init; }
}

/// <summary>
/// RQL («زبان پرس‌وجوی روال», JQL-like): text ⇄ the shared condition language (<see cref="Condition"/>) plus a sort.
/// <code>
///   مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی») مرتب بر اساس مبلغ نزولی
///   amount > 500000000 AND status IN ("ثبت‌شده", "در حال بررسی") ORDER BY amount DESC
/// </code>
/// No new evaluator: the compiled condition runs through <see cref="ConditionEvaluator"/> and <see cref="ConditionSql"/>.
/// Persian digits, Arabic ی/ک and labels are accepted everywhere; dates are Jalali (1404/07/15) or ISO (2025-10-07),
/// relative (-7d, -2w, -3m, +1d) or functions (today(), startOfMonth() …) in Tehran time (<see cref="Jalali"/>: Asia/Tehran, +03:30
/// and +04:30 in the summers of daylight saving before 1401).
/// web/src/lib/rql.ts is the same parser, compiler and formatter; both pass tests/Raval.Tests/Core/rql-cases.json.
/// Guide: docs/RQL_FA.md.
/// </summary>
public static class Rql
{
    public const int MaxLength = 4000;
    private const int MaxDepth = 16;
    private const int MaxErrors = 20;

    public static RqlResult Parse(string? text, IReadOnlyList<RqlField> fields, RqlOptions? options = null) =>
        new Parser(text ?? "", fields, options ?? new RqlOptions()).Run();

    public static string Format(JsonNode? condition, IReadOnlyList<RqlSort>? sort, IReadOnlyList<RqlField> fields, RqlFormatOptions? options = null)
    {
        var f = new Formatter(fields, options ?? new RqlFormatOptions());
        var text = condition is null || Condition.IsEmpty(condition) ? "" : f.Node(condition);
        if (sort is { Count: > 0 }) text = (text.Length > 0 ? text + " " : "") + f.Sort(sort);
        return text;
    }

    /// <summary>
    /// Server-side parse: names of people, groups and units (usernames, display names, group/unit names or unit
    /// codes) are looked up in the directory (only for people who may browse it) and replaced by their ids.
    /// </summary>
    public static async Task<RqlResult> ParseResolved(Db db, AccessService access, UserContext who, string? text, IReadOnlyList<RqlField> fields,
        DateTime nowUtc, CancellationToken ct = default)
    {
        var first = Parse(text, fields, new RqlOptions { NowUtc = nowUtc });
        if (first.Names.Count == 0) return first;
        var directory = who.IsSystem || who.User is not null && (await access.Global(who, ct)).Has(Perm.ViewDirectory);
        var found = directory ? await LookupNames(db, first.Names, ct) : [];
        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var second = Parse(text, fields, new RqlOptions
        {
            NowUtc = nowUtc,
            ResolveName = (kind, name) =>
            {
                if (!directory) return (null, M.NoDirectory);
                if (!found.TryGetValue((kind, KeyNorm(name)), out var ids) || ids.Count == 0) return (null, M.NameNotFound(kind, name));
                if (ids.Count > 1) return (null, M.NameAmbiguous(kind, name));
                resolved[kind + ":" + ids[0]] = name;
                return (ids[0], null);
            },
        });
        return new RqlResult
        {
            Condition = second.Condition, Sort = second.Sort, Errors = second.Errors, Names = second.Names, Persian = second.Persian, Resolved = resolved,
        };
    }

    /// <summary>The canonical text of a parse: the person's keyword language, names they wrote instead of ids.</summary>
    public static string Text(RqlResult r, IReadOnlyList<RqlField> fields, string? original) =>
        !r.Ok ? original ?? "" : Format(r.Condition, r.Sort, fields, new RqlFormatOptions
        {
            Persian = r.Persian,
            NameOf = (kind, id) => r.Resolved.TryGetValue(kind + ":" + id, out var name) ? name : null,
        });

    /// <summary>400 with the Persian messages (errors.rql) and their positions (extra.rql) for search endpoints.</summary>
    public static ApiException Problem(RqlResult r) =>
        new(400, "rql_invalid", "عبارت جستجو درست نیست.")
        {
            Errors = new Dictionary<string, string[]> { ["rql"] = [.. r.Errors.Select(e => e.Message)] },
            Extra = new { rql = r.Errors.Select(e => new { e.Message, e.Start, e.End }).ToList() },
        };

    private static async Task<Dictionary<(string, string), List<string>>> LookupNames(Db db, List<RqlName> names, CancellationToken ct)
    {
        var map = new Dictionary<(string, string), List<string>>();
        foreach (var group in names.GroupBy(n => n.Kind))
        {
            var wanted = group.Select(n => KeyNorm(n.Text)).Distinct().ToArray();
            // names compared the way KeyNorm does: fa_normalize, hamza above (U+0654) dropped, spaces collapsed
            static string Norm(string column) => $"btrim(regexp_replace(replace(core.fa_normalize({column}), chr(1620), ''), '\\s+', ' ', 'g'))";
            var sql = group.Key switch
            {
                // a username wins over display names that happen to be equal to it
                "user" => $"""
                    select id::text as id, lower(username::text) as name, 0 as rank from iam.users where deleted_at is null and lower(username::text) = any(@names)
                    union all
                    select id::text, {Norm("display_name")}, 1 from iam.users where deleted_at is null and {Norm("display_name")} = any(@names)
                    """,
                "group" => $"select id::text as id, {Norm("name")} as name, 0 as rank from iam.groups where deleted_at is null and {Norm("name")} = any(@names)",
                _ => $"""
                    select id::text as id, lower(code) as name, 0 as rank from iam.org_units where deleted_at is null and code is not null and lower(code) = any(@names)
                    union all
                    select id::text, {Norm("name")}, 1 from iam.org_units where deleted_at is null and {Norm("name")} = any(@names)
                    """,
            };
            var rows = await db.Query<(string Id, string Name, int Rank)>(sql, new { names = wanted }, ct);
            foreach (var bucket in rows.GroupBy(r => KeyNorm(r.Name)))
            {
                var best = bucket.Min(r => r.Rank);
                map[(group.Key, bucket.Key)] = bucket.Where(r => r.Rank == best).Select(r => r.Id).Distinct().ToList();
            }
        }
        return map;
    }

    // ================================================================== field families

    /// <summary>How RQL treats a field type: text, number, date (date only), datetime (instants), bool, choice, multi,
    /// user, users, group, unit or none (not searchable).</summary>
    public static string Family(string? type) => type switch
    {
        "number" or "currency" or "percent" or "rating" or "slider" => "number",
        "date" => "date",
        "datetime" => "datetime",
        "checkbox" or "switch" => "bool",
        "select" or "radio" => "choice",
        "multiselect" or "checkboxes" => "multi",
        "user" => "user",
        "users" => "users",
        "group" => "group",
        "orgUnit" => "unit",
        "grid" or "files" or "html" or "divider" => "none",
        _ => "text",
    };

    public static bool Sortable(RqlField f) => Family(f.Type) is not ("multi" or "users" or "none");

    // ================================================================== characters and normalisation

    private const char Zwnj = (char)0x200C;
    private static readonly string HamzaAbove = ((char)0x0654).ToString();

    /// <summary>0–9 for Latin, Persian (۰–۹) and Arabic-Indic (٠–٩) digits, else -1.</summary>
    private static int DigitOf(char c) =>
        c is >= '0' and <= '9' ? c - '0' : c >= 0x06F0 && c <= 0x06F9 ? c - 0x06F0 : c >= 0x0660 && c <= 0x0669 ? c - 0x0660 : -1;

    private static bool IsSpace(char c) => (int)c switch
    {
        0x20 or 0x09 or 0x0A or 0x0D or 0x0C or 0x0B or 0xA0 or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 or 0xFEFF => true,
        >= 0x2000 and <= 0x200F => true, // en quad … hair space, zero-width space/non-joiner/joiner, LRM, RLM
        >= 0x202A and <= 0x202E => true, // bidi embeddings and overrides
        >= 0x2066 and <= 0x2069 => true, // bidi isolates
        _ => false,
    };

    private static bool IsMark(char c) => char.GetUnicodeCategory(c) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    private static bool IsIdentStart(char c) => char.IsLetter(c) || c == '_' || c == '$';
    private static bool IsIdentPart(char c) => char.IsLetter(c) || char.IsDigit(c) || IsMark(c) || c == '_' || c == '.' || c == Zwnj;

    /// <summary>The text without the spaces <see cref="IsSpace"/> knows at either end (string.Trim and JavaScript's trim()
    /// disagree on U+FEFF and U+0085; both parsers trim alike).</summary>
    private static string TrimSpace(string s)
    {
        int start = 0, end = s.Length;
        while (start < end && IsSpace(s[start])) start++;
        while (end > start && IsSpace(s[end - 1])) end--;
        return s[start..end];
    }

    /// <summary>A value the formatter writes as IS EMPTY: missing, null, an empty list or object, or text of spaces only.</summary>
    private static bool Blank(JsonNode? n) => n switch
    {
        null => true,
        JsonArray a => a.Count == 0,
        JsonObject o => o.Count == 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => TrimSpace(v.GetValue<string>()).Length == 0,
        JsonValue v => v.GetValueKind() == JsonValueKind.Null,
        _ => false,
    };

    /// <summary>Comparison form of names and keywords: PersianText.Normalize, hamza above dropped, spaces collapsed. İ (U+0130)
    /// is i first, where .NET keeps it and JavaScript's toLowerCase gives i + U+0307.</summary>
    public static string KeyNorm(string? s)
    {
        var n = PersianText.Normalize(s?.Replace('İ', 'i')).Replace(HamzaAbove, "");
        var sb = new StringBuilder(n.Length);
        var space = false;
        foreach (var ch in n)
        {
            if (IsSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Latin(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s) { var d = DigitOf(ch); sb.Append(d >= 0 ? (char)('0' + d) : ch); }
        return sb.ToString();
    }

    private static string Clip(string s) => s.Length > 40 ? s[..40] + "…" : s;

    private static readonly Regex GuidRx = new("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);

    // ================================================================== keywords

    private static readonly string[][] And = [["and"], ["و"]];
    private static readonly string[][] Or = [["or"], ["یا"]];
    private static readonly string[][] Not = [["not"], ["نه"]];
    private static readonly string[][] In = [["in"], ["در"]];
    private static readonly string[][] NotIn = [["not", "in"], ["نه", "در"]];
    private static readonly string[][] IsEmptyKw = [["is", "empty"], ["is", "null"], ["خالی", "است"]];
    private static readonly string[][] IsNotEmptyKw = [["is", "not", "empty"], ["is", "not", "null"], ["خالی", "نیست"]];
    private static readonly string[][] Between = [["between"], ["بین"]];
    private static readonly string[][] OrderBy = [["order", "by"], ["مرتب", "بر", "اساس"], ["مرتب", "سازی", "بر", "اساس"]];
    private static readonly string[][] Asc = [["asc"], ["صعودی"]];
    private static readonly string[][] Desc = [["desc"], ["نزولی"]];

    /// <summary>Words that can never be a bare field name (quote such a field: «در»).</summary>
    private static readonly HashSet<string> Reserved = ["and", "or", "not", "in", "is", "between", "و", "یا", "نه", "در", "بین"];

    /// <summary>Every keyword word: names equal to one are quoted by the formatter.</summary>
    private static readonly HashSet<string> KeywordWords =
    [
        "and", "or", "not", "in", "is", "empty", "null", "between", "order", "by", "asc", "desc", "true", "false",
        "و", "یا", "نه", "در", "خالی", "است", "نیست", "بین", "مرتب", "سازی", "بر", "اساس", "صعودی", "نزولی", "بله", "خیر",
    ];

    private static readonly Dictionary<string, string> Functions = new()
    {
        ["currentuser"] = "currentUser", ["mygroups"] = "myGroups", ["myunit"] = "myUnit", ["myunittree"] = "myUnitTree",
        ["today"] = "today", ["now"] = "now", ["startofweek"] = "startOfWeek", ["endofweek"] = "endOfWeek",
        ["startofmonth"] = "startOfMonth", ["endofmonth"] = "endOfMonth", ["startofyear"] = "startOfYear", ["endofyear"] = "endOfYear",
        ["من"] = "currentUser", ["امروز"] = "today", ["اکنون"] = "now", ["الان"] = "now",
    };

    private static readonly HashSet<string> NoArgFunctions = ["currentUser", "myGroups", "myUnit", "myUnitTree", "now"];

    /// <summary>Functions that give a day (for date and date-time fields).</summary>
    private static readonly HashSet<string> DayFunctions = ["today", "startOfWeek", "endOfWeek", "startOfMonth", "endOfMonth", "startOfYear", "endOfYear"];

    private static readonly HashSet<string> Refs =
    [
        "user.id", "user.username", "user.title", "user.employeeNo", "user.managerId", "user.orgUnitId", "user.orgUnitPath", "user.groups",
        "user.roles", "env.now", "env.today", "env.hour", "env.weekday", "env.ip",
    ];

    private static bool KnownRef(string r) => Refs.Contains(r) || r.StartsWith("user.attributes.", StringComparison.Ordinal) && r.Length > 16;

    // ================================================================== messages (identical in web/src/lib/rql.ts)

    private static class M
    {
        public const string TooLong = "عبارت جستجو بیش از حد طولانی است.";
        public const string TooDeep = "پرانتزها بیش از حد تودرتو هستند.";
        public const string UnclosedString = "متن داخل گیومه بسته نشده است.";
        public const string NeedCondition = "عبارت ناتمام است؛ اینجا شرطی لازم است.";
        public const string ExtraClose = "پرانتز بسته اضافه است.";
        public const string UnclosedParen = "این پرانتز بسته نشده است.";
        public const string IsWhat = "پس از IS باید EMPTY یا NOT EMPTY بیاید.";
        public const string NotWhat = "پس از NOT باید IN بیاید.";
        public const string EmptyList = "فهرست مقادیر خالی است.";
        public const string ListUnclosed = "فهرست مقادیر بسته نشده است.";
        public const string EmptyText = "متن جستجو خالی است.";
        public const string NoDirectory = "برای نوشتن نام افراد، گروه‌ها و واحدها دسترسی «مشاهدهٔ کاربران» لازم است.";
        public static string BadChar(string c) => $"نویسهٔ «{c}» اینجا معنا ندارد.";
        public static string BadNumber(string t) => $"عدد «{Clip(t)}» درست نیست.";
        public static string ListZero(string t) =>
            $"عدد «{Clip(t)}» با صفر آغاز می‌شود؛ در فهرست مقادیر «,» مقدارها را از هم جدا می‌کند و جداکنندهٔ هزارگان آنجا «٬» است.";
        public static string LongNumber(string t) => $"عدد «{Clip(t)}» بیش از اندازه بزرگ یا پررقم است (حداکثر ۱۵ رقم معنادار).";
        public static string BadDate(string t) => $"تاریخ «{Clip(t)}» درست نیست؛ مثل 1404/07/15 یا 2025-10-07 بنویسید.";
        public static string FarDate(string t) => $"تاریخ «{Clip(t)}» بیش از حد دور است.";
        public static string NeedField(string t) => $"اینجا نام فیلد لازم است، نه «{Clip(t)}».";
        public static string UnknownField(string t) => $"فیلد «{Clip(t)}» شناخته نیست.";
        public static string UnknownFieldHint(string t, string hint) => $"فیلد «{Clip(t)}» شناخته نیست؛ منظورتان «{hint}» است؟";
        public static string AmbiguousField(string t) => $"چند فیلد با برچسب «{Clip(t)}» هست؛ کلید فیلد را بنویسید.";
        public static string NotAllowed(string label) => $"جستجو روی «{label}» برای شما مجاز نیست.";
        public static string NotSearchable(string label) => $"جستجو روی «{label}» ممکن نیست.";
        public static string NotSortable(string label) => $"مرتب‌سازی بر اساس «{label}» ممکن نیست.";
        public static string NeedOperator(string f) => $"پس از «{Clip(f)}» عملگر لازم است (مثل = یا > یا IN).";
        public static string NeedOperatorNot(string f, string t) => $"پس از «{Clip(f)}» عملگر لازم است، نه «{Clip(t)}».";
        public static string NeedValue(string op) => $"پس از «{Clip(op)}» مقدار لازم است.";
        public static string NeedValueNot(string op, string t) => $"پس از «{Clip(op)}» مقدار لازم است، نه «{Clip(t)}».";
        public static string Unexpected(string t) => $"«{Clip(t)}» اینجا انتظار نمی‌رفت؛ شاید «AND» یا «OR» جا افتاده است.";
        public static string NeedList(string op) => $"پس از «{Clip(op)}» فهرست مقادیر داخل پرانتز لازم است.";
        public static string ListSep(string t) => $"در فهرست مقادیر «,» یا «)» لازم است، نه «{Clip(t)}».";
        public static string NeedAnd(string op) => $"پس از مقدار اول «{Clip(op)}» واژهٔ AND لازم است.";
        public static string NeedSortField(string after) => $"پس از «{Clip(after)}» نام فیلد لازم است.";
        public static string UnknownFunction(string n) => $"تابع «{Clip(n)}» شناخته نیست.";
        public static string FunctionArg(string n) => $"ورودی تابع «{n}()» باید یک عدد صحیح باشد.";
        public static string FunctionNoArg(string n) => $"تابع «{n}()» ورودی نمی‌گیرد.";
        public static string FunctionUnclosed(string n) => $"پرانتز تابع «{Clip(n)}» بسته نشده است.";
        public static string FunctionNotFor(string n, string label) => $"تابع «{n}()» برای «{label}» به کار نمی‌رود.";
        public static string UnknownRef(string r) => $"ویژگی «{Clip(r)}» شناخته نیست.";
        public static string OpNotFor(string op, string label) => $"عملگر «{Clip(op)}» برای «{label}» به کار نمی‌رود.";
        public static string NotNumber(string label, string v) => $"«{label}» عددی است و «{Clip(v)}» عدد نیست.";
        public static string NotDate(string label, string v) => $"«{label}» تاریخ است و «{Clip(v)}» تاریخ نیست؛ مثل 1404/07/15 بنویسید.";
        public static string NotBool(string label, string v) => $"«{label}» بله/خیر است؛ به جای «{Clip(v)}» بنویسید true یا false.";
        public static string NotOption(string v, string label) => $"«{Clip(v)}» از گزینه‌های «{label}» نیست.";
        public static string Quote(string v) => $"مقدار «{Clip(v)}» را داخل گیومه بنویسید.";
        public static string BadValue(string label, string v) => $"مقدار «{Clip(v)}» برای «{label}» درست نیست.";

        public static string NameNotFound(string kind, string name) => kind switch
        {
            "user" => $"کاربر «{Clip(name)}» پیدا نشد.",
            "group" => $"گروه «{Clip(name)}» پیدا نشد.",
            _ => $"واحد «{Clip(name)}» پیدا نشد.",
        };

        public static string NameAmbiguous(string kind, string name) => kind switch
        {
            "user" => $"چند کاربر با نام «{Clip(name)}» هست؛ نام کاربری را بنویسید.",
            "group" => $"چند گروه با نام «{Clip(name)}» هست.",
            _ => $"چند واحد با نام «{Clip(name)}» هست؛ کد واحد را بنویسید.",
        };
    }

    // ================================================================== tokens

    private enum TK { Ident, Str, Num, Date, Rel, Op, LParen, RParen, Comma, End, Bad }

    private sealed class Tok
    {
        public TK Kind;
        public int Start, End;
        /// <summary>The source text of the token.</summary>
        public string Raw = "";
        /// <summary>Ident: as written; Str: content; Num: canonical number (Latin digits, no separators); Op: canonical operator.</summary>
        public string Value = "";
        /// <summary>Ident: normalised words (keyword matching).</summary>
        public string[] Words = [];
        /// <summary>Date: the Gregorian day.</summary>
        public Day Day;
        /// <summary>Rel: signed amount and unit (d w m y).</summary>
        public int Amount;
        public char Unit;
        /// <summary>Bad: the error message.</summary>
        public string Message = "";
        /// <summary>Str: the first / last character is an escaped star (\*), no wildcard of ~.</summary>
        public bool LiteralLead, LiteralTrail;
    }

    private static List<Tok> Lex(string s)
    {
        var list = new List<Tok>();
        var i = 0;
        var n = s.Length;
        // inside the parentheses of IN ( … ) (inList = their depth) ',' between digits groups thousands only when the list
        // separates its values with «, » or «،»; in «(100,200,300)» it separates the values
        var inList = 0;
        var listGroups = true;
        while (i < n)
        {
            var c = s[i];
            if (IsSpace(c)) { i++; continue; }
            Tok t;
            if (c == '(')
            {
                t = Simple(TK.LParen, s, i, i + 1);
                if (inList > 0) inList++;
                else if (list.Count > 0 && list[^1] is { Kind: TK.Ident, Words: [.., "in" or "در"] })
                {
                    inList = 1;
                    listGroups = SpacedList(s, i);
                }
            }
            else if (c == ')')
            {
                t = Simple(TK.RParen, s, i, i + 1);
                if (inList > 0) inList--;
            }
            else if (c is ',' or '،') t = Simple(TK.Comma, s, i, i + 1);
            else if (c == '"') t = Quoted(s, i, '"');
            else if (c == '«') t = Quoted(s, i, '»');
            else if (c is '=' or '!' or '<' or '>' or '~') t = Operator(s, i);
            else if (c is '-' or '+' && i + 1 < n && DigitOf(s[i + 1]) >= 0) t = Signed(s, i, inList == 0 || listGroups);
            else if (DigitOf(c) >= 0) t = DateToken(s, i) ?? NumberToken(s, i, i, false, inList == 0 || listGroups);
            else if (IsIdentStart(c))
            {
                var j = i + 1;
                while (j < n && IsIdentPart(s[j])) j++;
                t = Simple(TK.Ident, s, i, j);
                t.Value = t.Raw;
                t.Words = KeyNorm(t.Raw).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            }
            else t = Bad(s, i, i + 1, M.BadChar(c.ToString()));
            list.Add(t);
            if (t.Kind == TK.Bad) break;
            i = t.End;
        }
        list.Add(new Tok { Kind = TK.End, Start = n, End = n });
        return list;
    }

    /// <summary>Whether the value list opening at <paramref name="open"/> separates its values with «, » or «،» (outside quotes).</summary>
    private static bool SpacedList(string s, int open)
    {
        var depth = 0;
        for (var j = open; j < s.Length; j++)
        {
            var c = s[j];
            if (c is '"' or '«')
            {
                var close = c == '"' ? '"' : '»';
                for (j++; j < s.Length && s[j] != close; j++)
                    if (close == '"' && s[j] == '\\') j++;
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return false;
            else if (depth == 1 && (c == '،' || c == ',' && j + 1 < s.Length && IsSpace(s[j + 1]))) return true;
        }
        return false;
    }

    private static Tok Simple(TK kind, string s, int start, int end) => new() { Kind = kind, Start = start, End = end, Raw = s[start..end] };

    private static Tok Bad(string s, int start, int end, string message) => new() { Kind = TK.Bad, Start = start, End = end, Raw = s[start..end], Message = message };

    /// <summary>«…» as written; "…" with \" \\ and \* (a star that is no wildcard of ~) escaped.</summary>
    private static Tok Quoted(string s, int start, char close)
    {
        var sb = new StringBuilder();
        var escapedStars = new List<int>();
        var j = start + 1;
        while (j < s.Length)
        {
            var ch = s[j];
            if (close == '"' && ch == '\\' && j + 1 < s.Length && s[j + 1] is '"' or '\\' or '*')
            {
                if (s[j + 1] == '*') escapedStars.Add(sb.Length);
                sb.Append(s[j + 1]);
                j += 2;
                continue;
            }
            if (ch == close)
            {
                var t = Simple(TK.Str, s, start, j + 1);
                t.Value = sb.ToString();
                t.LiteralLead = escapedStars.Contains(0);
                t.LiteralTrail = sb.Length > 0 && escapedStars.Contains(sb.Length - 1);
                return t;
            }
            sb.Append(ch);
            j++;
        }
        return Bad(s, start, s.Length, M.UnclosedString);
    }

    private static Tok Operator(string s, int i)
    {
        var two = i + 1 < s.Length ? s.Substring(i, 2) : "";
        if (two is "!=" or "!~" or "<>" or "<=" or ">=")
        {
            var t = Simple(TK.Op, s, i, i + 2);
            t.Value = two == "<>" ? "!=" : two;
            return t;
        }
        if (s[i] == '!') return Bad(s, i, i + 1, M.BadChar("!"));
        var one = Simple(TK.Op, s, i, i + 1);
        one.Value = s[i].ToString();
        return one;
    }

    private static Tok Signed(string s, int i, bool commaGroups)
    {
        var j = i + 1;
        while (j < s.Length && DigitOf(s[j]) >= 0) j++;
        if (j < s.Length && "dwmyDWMY".IndexOf(s[j]) >= 0 && (j + 1 >= s.Length || !IsIdentPart(s[j + 1])))
        {
            var digits = Latin(s[(i + 1)..j]);
            if (digits.Length > 5) return Bad(s, i, j + 1, M.BadNumber(s[i..(j + 1)]));
            var t = Simple(TK.Rel, s, i, j + 1);
            t.Amount = int.Parse(digits, CultureInfo.InvariantCulture) * (s[i] == '-' ? -1 : 1);
            t.Unit = char.ToLowerInvariant(s[j]);
            t.Value = (s[i] == '-' ? "-" : "+") + t.Amount.ToString(CultureInfo.InvariantCulture).TrimStart('-') + t.Unit;
            return t;
        }
        return NumberToken(s, i, i + 1, s[i] == '-', commaGroups);
    }

    /// <summary>A number; ',' groups thousands only outside value lists (<paramref name="commaGroups"/>), '٬' everywhere.</summary>
    private static Tok NumberToken(string s, int start, int first, bool negative, bool commaGroups)
    {
        var n = s.Length;
        var k = first;
        var digits = new StringBuilder();
        while (k < n && DigitOf(s[k]) >= 0) digits.Append((char)('0' + DigitOf(s[k++])));
        if (k - first <= 3)
            while (k + 3 < n && (s[k] == '٬' || commaGroups && s[k] == ',') && DigitOf(s[k + 1]) >= 0 && DigitOf(s[k + 2]) >= 0 && DigitOf(s[k + 3]) >= 0
                   && (k + 4 >= n || DigitOf(s[k + 4]) < 0))
            {
                for (var x = 1; x <= 3; x++) digits.Append((char)('0' + DigitOf(s[k + x])));
                k += 4;
            }
        var fraction = "";
        if (k + 1 < n && s[k] is '.' or '٫' && DigitOf(s[k + 1]) >= 0)
        {
            var f = new StringBuilder();
            k++;
            while (k < n && DigitOf(s[k]) >= 0) f.Append((char)('0' + DigitOf(s[k++])));
            fraction = "." + f;
        }
        if (k < n && IsIdentPart(s[k]))
        {
            while (k < n && IsIdentPart(s[k])) k++;
            return Bad(s, start, k, M.BadNumber(s[start..k]));
        }
        var t = Simple(TK.Num, s, start, k);
        t.Value = (negative ? "-" : "") + digits + fraction;
        return t;
    }

    /// <summary>yyyy/mm/dd or yyyy-mm-dd: Jalali when the year is 1200–1600, Gregorian when it is 1700–2999.</summary>
    private static Tok? DateToken(string s, int i)
    {
        var n = s.Length;
        for (var x = 0; x < 4; x++) if (i + x >= n || DigitOf(s[i + x]) < 0) return null;
        var k = i + 4;
        if (k >= n || s[k] is not ('/' or '-')) return null;
        var sep = s[k];
        int Part(ref int p)
        {
            var start = p;
            var v = 0;
            while (p < n && p - start < 2 && DigitOf(s[p]) >= 0) v = v * 10 + DigitOf(s[p++]);
            return p == start ? -1 : v;
        }
        var p1 = k + 1;
        var month = Part(ref p1);
        if (month < 0 || p1 >= n || s[p1] != sep) return null;
        var p2 = p1 + 1;
        var day = Part(ref p2);
        if (day < 0) return null;
        var end = p2;
        if (end < n && (DigitOf(s[end]) >= 0 || IsIdentPart(s[end]) || s[end] == ':'))
        {
            while (end < n && (IsIdentPart(s[end]) || s[end] == ':')) end++;
            return Bad(s, i, end, M.BadDate(s[i..end]));
        }
        var year = DigitOf(s[i]) * 1000 + DigitOf(s[i + 1]) * 100 + DigitOf(s[i + 2]) * 10 + DigitOf(s[i + 3]);
        var d = ValidDate(year, month, day);
        if (d is null) return Bad(s, i, end, M.BadDate(s[i..end]));
        var t = Simple(TK.Date, s, i, end);
        t.Day = d.Value;
        t.Value = Latin(t.Raw);
        return t;
    }

    /// <summary>A written date as a Gregorian day: Jalali years 1200–1600, Gregorian 1700–2999.</summary>
    private static Day? ValidDate(int y, int m, int d)
    {
        if (m is < 1 or > 12 || d < 1) return null;
        if (y is >= 1200 and <= 1600) return d <= JalaliMonthDays(y, m) ? FromJalali(y, m, d) : null;
        if (y is >= 1700 and <= 2999) return d <= DateTime.DaysInMonth(y, m) ? new Day(y, m, d) : null;
        return null;
    }

    // ================================================================== calendar (Tehran time as Jalali and web/src/lib/jalali.ts)

    private readonly record struct Day(int Y, int M, int D)
    {
        public DateTime Date => new(Y, M, D, 0, 0, 0, DateTimeKind.Utc);
        public Day Add(int days) { var x = Date.AddDays(days); return new Day(x.Year, x.Month, x.Day); }
        public string Iso => $"{Y:0000}-{M:00}-{D:00}";
        /// <summary>Tehran midnight of this day as a UTC instant (01:00 on a day whose midnight the clocks skipped).</summary>
        public string Start => Instant(Jalali.FromTehran(Date));
        public int DaysSinceSaturday => ((int)Date.DayOfWeek + 1) % 7;
    }

    // The Jalali calendar of web/src/lib/jalali.ts and SQL core.g2j (the 33-year arithmetic cycle), so that both parsers and
    // the database read every year alike (.NET's PersianCalendar differs from it in 1502–1503 and 1535–1536).

    private static readonly int[] GregorianMonthStarts = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334];

    private static Day FromJalali(int jy, int jm, int jd)
    {
        jy += 1595;
        var days = -355668 + 365 * jy + jy / 33 * 8 + (jy % 33 + 3) / 4 + jd + (jm < 7 ? (jm - 1) * 31 : (jm - 7) * 30 + 186);
        var gy = 400 * (days / 146097);
        days %= 146097;
        if (days > 36524)
        {
            gy += 100 * (--days / 36524);
            days %= 36524;
            if (days >= 365) days++;
        }
        gy += 4 * (days / 1461);
        days %= 1461;
        if (days > 365)
        {
            gy += (days - 1) / 365;
            days = (days - 1) % 365;
        }
        var gd = days + 1;
        var leap = gy % 4 == 0 && gy % 100 != 0 || gy % 400 == 0;
        var gm = 1;
        for (; gm <= 12 && gd > GregorianMonthDays(gm, leap); gm++) gd -= GregorianMonthDays(gm, leap);
        return new Day(gy, gm, gd);
    }

    private static int GregorianMonthDays(int m, bool leap) => m == 2 ? (leap ? 29 : 28) : m is 4 or 6 or 9 or 11 ? 30 : 31;

    private static (int Y, int M, int D) ToJalali(Day day)
    {
        var gy2 = day.M > 2 ? day.Y + 1 : day.Y;
        var days = 355666 + 365 * day.Y + (gy2 + 3) / 4 - (gy2 + 99) / 100 + (gy2 + 399) / 400 + day.D + GregorianMonthStarts[day.M - 1];
        var jy = -1595 + 33 * (days / 12053);
        days %= 12053;
        jy += 4 * (days / 1461);
        days %= 1461;
        if (days > 365)
        {
            jy += (days - 1) / 365;
            days = (days - 1) % 365;
        }
        return days < 186 ? (jy, 1 + days / 31, 1 + days % 31) : (jy, 7 + (days - 186) / 30, 1 + (days - 186) % 30);
    }

    private static bool JalaliLeap(int y) => ToJalali(FromJalali(y, 12, 30)) == (y, 12, 30);

    private static int JalaliMonthDays(int y, int m) => m <= 6 ? 31 : m <= 11 ? 30 : JalaliLeap(y) ? 30 : 29;

    /// <summary>A computed day (relative dates, date functions) stays within the years written dates may name: Gregorian
    /// 1700–2999 (Jalali 1200–1600 lies inside them); null outside them.</summary>
    private static Day? Bounded(Day d) => d.Y is >= 1700 and <= 2999 ? d : null;

    /// <summary>A Jalali day, its day of month clamped to the month's length; null outside the years dates may name.</summary>
    private static Day? JalaliDay(int y, int m, int d) => y is < 1000 or > 3000 ? null : Bounded(FromJalali(y, m, Math.Min(d, JalaliMonthDays(y, m))));

    private static (int Y, int M) AddMonths(int y, int m, int add)
    {
        var total = y * 12 + (m - 1) + add;
        var ny = (int)Math.Floor(total / 12.0);
        return (ny, total - ny * 12 + 1);
    }

    private static string Instant(DateTime utc) => utc.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    private static readonly Regex CanonicalInstantRx = new("^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$", RegexOptions.CultureInvariant);

    /// <summary>A written instant within the years dates may name, in UTC (as the formatter writes it back), else null.</summary>
    private static string? BoundedInstant(DateTime utc) => utc.Year is >= 1700 and <= 2999 ? Instant(utc) : null;

    private static Day TodayOf(DateTime nowUtc)
    {
        var t = Jalali.ToTehran(nowUtc);
        return new Day(t.Year, t.Month, t.Day);
    }

    private static readonly Regex DayRx = new("^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})$", RegexOptions.CultureInvariant);
    private static readonly Regex LocalRx = new("^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})[ T]([0-9]{1,2}):([0-9]{2})(?::([0-9]{2}))?$", RegexOptions.CultureInvariant);
    private static readonly Regex ZonedRx = new("^([0-9]{4})-([0-9]{2})-([0-9]{2})T([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\\.[0-9]+)?)?(Z|[+-][0-9]{2}:?[0-9]{2})$", RegexOptions.CultureInvariant);

    /// <summary>Quoted dates: a day (Jalali or ISO), a Tehran wall-clock time (1404/07/15 10:30) or an ISO instant with a zone.</summary>
    private static (Day? Day, string? Instant) DateText(string text)
    {
        var s = TrimSpace(Latin(text));
        var m = DayRx.Match(s);
        if (m.Success)
        {
            var d = ValidDate(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            return (d, null);
        }
        m = LocalRx.Match(s);
        if (m.Success)
        {
            var d = ValidDate(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value));
            int hh = int.Parse(m.Groups[4].Value), mm = int.Parse(m.Groups[5].Value), ss = m.Groups[6].Success ? int.Parse(m.Groups[6].Value) : 0;
            if (d is null || hh > 23 || mm > 59 || ss > 59) return (null, null);
            return (null, BoundedInstant(Jalali.FromTehran(d.Value.Date.AddHours(hh).AddMinutes(mm).AddSeconds(ss))));
        }
        m = ZonedRx.Match(s);
        if (m.Success)
        {
            int y = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value), d = int.Parse(m.Groups[3].Value);
            int hh = int.Parse(m.Groups[4].Value), mm = int.Parse(m.Groups[5].Value), ss = m.Groups[6].Success ? int.Parse(m.Groups[6].Value) : 0;
            if (y is < 1700 or > 2999 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) || hh > 23 || mm > 59 || ss > 59) return (null, null);
            var zone = m.Groups[7].Value;
            var offset = 0;
            if (zone != "Z")
            {
                var z = zone.Replace(":", "");
                offset = (int.Parse(z.Substring(1, 2)) * 60 + int.Parse(z.Substring(3, 2))) * (z[0] == '-' ? -1 : 1);
            }
            return (null, BoundedInstant(new DateTime(y, mo, d, hh, mm, ss, DateTimeKind.Utc).AddMinutes(-offset)));
        }
        return (null, null);
    }

    /// <summary>A written number whose whole part has more than one digit and starts with 0 (000, 050).</summary>
    private static bool LeadingZero(string raw)
    {
        var s = Latin(raw).TrimStart('-', '+');
        var point = s.IndexOfAny(['.', '٫']);
        var whole = point < 0 ? s : s[..point];
        return whole.Length > 1 && whole[0] == '0';
    }

    /// <summary>Numbers written as text: Persian digits, thousands separators, the Persian decimal separator.</summary>
    private static string? NumberText(string text)
    {
        var s = TrimSpace(Latin(text)).Replace(",", "").Replace("٬", "").Replace("٫", ".");
        return Regex.IsMatch(s, "^-?[0-9]+(\\.[0-9]+)?$", RegexOptions.CultureInvariant) ? s : null;
    }

    /// <summary>
    /// The largest numbers both parsers read exactly: at most 15 significant digits (what a JavaScript number keeps) and at
    /// most 28 digits before or after the point (what a decimal holds).
    /// </summary>
    private const int MaxSignificantDigits = 15;
    private const int MaxNumberDigits = 28;

    /// <summary>A canonical number (-?digits(.digits)?) as JSON: a long or a decimal; null when it has too many digits.</summary>
    private static JsonNode? NumberNode(string canonical)
    {
        var s = CanonicalNumber(canonical);
        var unsigned = s.TrimStart('-');
        var point = unsigned.IndexOf('.');
        var whole = point < 0 ? unsigned : unsigned[..point];
        var fraction = point < 0 ? "" : unsigned[(point + 1)..];
        var significant = (whole + fraction).TrimStart('0').TrimEnd('0');
        if (whole.TrimStart('0').Length > MaxNumberDigits || fraction.Length > MaxNumberDigits || significant.Length > MaxSignificantDigits) return null;
        if (point < 0 && long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
        return JsonValue.Create(decimal.Parse(s, NumberStyles.Number, CultureInfo.InvariantCulture));
    }

    /// <summary>A canonical number without leading zeros, trailing zeros after the point or a negative zero (00120.50 → 120.5).</summary>
    private static string CanonicalNumber(string canonical)
    {
        var negative = canonical.StartsWith('-');
        var s = negative ? canonical[1..] : canonical;
        var point = s.IndexOf('.');
        var whole = (point < 0 ? s : s[..point]).TrimStart('0');
        var fraction = point < 0 ? "" : s[(point + 1)..].TrimEnd('0');
        var text = (whole.Length == 0 ? "0" : whole) + (fraction.Length > 0 ? "." + fraction : "");
        return negative && text != "0" ? "-" + text : text;
    }

    private static string NumberString(decimal d)
    {
        var s = d.ToString(CultureInfo.InvariantCulture);
        if (s.Contains('.')) s = s.TrimEnd('0').TrimEnd('.');
        return s == "-0" ? "0" : s;
    }

    // ================================================================== condition nodes

    private static JsonObject Leaf(string field, string op, JsonNode? value = null, bool hasValue = true)
    {
        var o = new JsonObject { ["field"] = field, ["op"] = op };
        if (hasValue) o["value"] = value;
        return o;
    }

    private static JsonObject Bare(string field, string op) => new() { ["field"] = field, ["op"] = op };

    private static JsonObject RefLeaf(string field, string op, string path) => new() { ["field"] = field, ["op"] = op, ["ref"] = path };

    private static JsonNode Group(string kind, List<JsonNode> items)
    {
        var list = new JsonArray();
        foreach (var x in items)
        {
            if (x is JsonObject o && o.Count == 1 && o[kind] is JsonArray inner)
                foreach (var y in inner.ToList()) { inner.Remove(y); list.Add(y); }
            else list.Add(x);
        }
        return new JsonObject { [kind] = list };
    }

    private static JsonNode NotOf(JsonNode n) => new JsonObject { ["not"] = n };

    // ================================================================== parser

    private enum VK { Str, Num, Date, Rel, Func, Ref, Bool, Empty }

    private sealed class Val
    {
        public VK Kind;
        public int Start, End;
        public string Raw = "";
        public string Text = "";
        public bool Quoted;
        public Day Day;
        public int Amount;
        public char Unit;
        public string Name = "";
        public int? Arg;
        public bool Bool;
        /// <summary>Str: the first / last character is an escaped star (no wildcard of ~).</summary>
        public bool LiteralLead, LiteralTrail;
    }

    private sealed class Parser(string text, IReadOnlyList<RqlField> fields, RqlOptions opt)
    {
        private readonly List<Tok> _t = text.Length > MaxLength ? [] : Lex(text);
        // the compared forms of the labels and keys, once per parse (a long text names many fields)
        private readonly string[] _labels = [.. fields.Select(f => KeyNorm(f.Label))];
        private readonly string[] _keys = [.. fields.Select(f => KeyNorm(f.Key))];
        private readonly List<RqlError> _errors = [];
        private readonly List<RqlName> _names = [];
        private readonly Day _today = TodayOf(opt.NowUtc);
        private int _p;
        private bool _fatal;
        private bool _persian;
        private int _depth;

        private Tok Peek(int k = 0) => _t[Math.Min(_p + k, _t.Count - 1)];

        public RqlResult Run()
        {
            if (text.Length > MaxLength)
                return new RqlResult { Errors = [new RqlError(M.TooLong, 0, text.Length)] };
            JsonNode? cond = null;
            var sort = new List<RqlSort>();
            if (Peek().Kind != TK.End && Match(OrderBy) == 0) cond = ParseOr();
            if (!_fatal && Match(OrderBy) is var ob and > 0)
            {
                var shown = Shown(ob);
                _p += ob;
                sort = ParseSort(shown);
            }
            if (!_fatal && Peek().Kind != TK.End)
            {
                var t = Peek();
                FailAt(t, t.Kind == TK.RParen ? M.ExtraClose : M.Unexpected(t.Raw));
            }
            if (_errors.Count > 0) return new RqlResult { Errors = _errors, Names = _names, Persian = _persian };
            return new RqlResult { Condition = cond, Sort = sort, Names = _names, Persian = _persian };
        }

        // ---------------------------------------------------------------- errors

        /// <summary>Records an error; after <see cref="MaxErrors"/> the text is read no further (a long text of misspelt names stays cheap).</summary>
        private void Error(string message, int start, int end)
        {
            if (_errors.Count >= MaxErrors) { _fatal = true; return; }
            _errors.Add(new RqlError(message, start, end));
            if (_errors.Count >= MaxErrors) _fatal = true;
        }

        private void Fail(string message, int start, int end)
        {
            Error(message, start, end);
            _fatal = true;
        }

        /// <summary>A syntax error at a token: a lexical error speaks for itself, the end of the text points after the last character.</summary>
        private void FailAt(Tok t, string message)
        {
            if (t.Kind == TK.Bad) Fail(t.Message, t.Start, t.End);
            else Fail(message, t.Start, t.End);
        }

        private JsonNode Err(string message, int start, int end)
        {
            Error(message, start, end);
            return new JsonObject();
        }

        // ---------------------------------------------------------------- keywords

        /// <summary>Tokens the keyword occupies at the cursor (0 = not there). Words of a token (ZWNJ-joined) must all match.</summary>
        private int Match(string[][] alternatives)
        {
            foreach (var phrase in alternatives)
            {
                var t = _p;
                var w = 0;
                var ok = true;
                foreach (var word in phrase)
                {
                    var tok = _t[Math.Min(t, _t.Count - 1)];
                    if (tok.Kind != TK.Ident || w >= tok.Words.Length || tok.Words[w] != word) { ok = false; break; }
                    if (++w == tok.Words.Length) { t++; w = 0; }
                }
                if (ok && w == 0)
                {
                    if (phrase[0][0] > 127) _persian = true;
                    return t - _p;
                }
            }
            return 0;
        }

        private string Shown(int tokens) => text[Peek().Start..Peek(tokens - 1).End];

        private static bool IsReserved(Tok t) => t.Kind == TK.Ident && t.Words.Length == 1 && Reserved.Contains(t.Words[0]);

        // ---------------------------------------------------------------- expressions

        private JsonNode? ParseOr()
        {
            var first = ParseAnd();
            if (_fatal) return null;
            var items = new List<JsonNode> { first! };
            while (Match(Or) is var n and > 0)
            {
                _p += n;
                var next = ParseAnd();
                if (_fatal) return null;
                items.Add(next!);
            }
            return items.Count == 1 ? first : Group("any", items);
        }

        private JsonNode? ParseAnd()
        {
            var first = ParseUnary();
            if (_fatal) return null;
            var items = new List<JsonNode> { first! };
            while (Match(And) is var n and > 0)
            {
                _p += n;
                var next = ParseUnary();
                if (_fatal) return null;
                items.Add(next!);
            }
            return items.Count == 1 ? first : Group("all", items);
        }

        private JsonNode? ParseUnary()
        {
            var t = Peek();
            if (Match(Not) is var n and > 0)
            {
                if (++_depth > MaxDepth) { Fail(M.TooDeep, t.Start, t.End); return null; }
                _p += n;
                var inner = ParseUnary();
                _depth--;
                return _fatal ? null : NotOf(inner!);
            }
            if (t.Kind == TK.LParen)
            {
                if (++_depth > MaxDepth) { Fail(M.TooDeep, t.Start, t.End); return null; }
                _p++;
                var e = ParseOr();
                if (_fatal) return null;
                var close = Peek();
                if (close.Kind != TK.RParen)
                {
                    if (close.Kind == TK.End) Fail(M.UnclosedParen, t.Start, t.End);
                    else FailAt(close, M.Unexpected(close.Raw));
                    return null;
                }
                _p++;
                _depth--;
                return e;
            }
            return ParseClause();
        }

        private JsonNode? ParseClause()
        {
            var ft = Peek();
            if (ft.Kind == TK.End) { Fail(M.NeedCondition, text.Length, text.Length); return null; }
            if (ft.Kind is not (TK.Ident or TK.Str) || IsReserved(ft)) { FailAt(ft, M.NeedField(ft.Raw)); return null; }
            _p++;
            (ft, var field) = FieldAt(ft);
            var fieldName = ft.Kind == TK.Str ? ft.Value : ft.Raw;
            var ot = Peek();
            if (ot.Kind == TK.Op)
            {
                _p++;
                var v = ParseValue(ot.Raw);
                if (_fatal) return null;
                return field is null ? new JsonObject() : Compare(field, ft, ot.Value, ot.Raw, ot, v!);
            }
            var notIn = Match(NotIn);
            var inCount = notIn > 0 ? 0 : Match(In);
            if (notIn > 0 || inCount > 0)
            {
                var negate = notIn > 0;
                var count = negate ? notIn : inCount;
                var shown = Shown(count);
                var opStart = ot.Start;
                var opEnd = Peek(count - 1).End;
                _p += count;
                var items = ParseList(shown);
                if (_fatal) return null;
                return field is null ? new JsonObject() : InList(field, ft, shown, opStart, opEnd, items!, negate);
            }
            if (Match(IsNotEmptyKw) is var ne and > 0)
            {
                _p += ne;
                return field is null || !Usable(field, ft) ? new JsonObject() : Bare(field.Key, "notEmpty");
            }
            if (Match(IsEmptyKw) is var ie and > 0)
            {
                _p += ie;
                return field is null || !Usable(field, ft) ? new JsonObject() : Bare(field.Key, "empty");
            }
            if (Match(Between) is var bw and > 0)
            {
                var shown = Shown(bw);
                var opStart = ot.Start;
                var opEnd = Peek(bw - 1).End;
                _p += bw;
                var a = ParseValue(shown);
                if (_fatal) return null;
                var andCount = Match(And);
                if (andCount == 0)
                {
                    var x = Peek();
                    if (x.Kind == TK.End) Fail(M.NeedAnd(shown), text.Length, text.Length);
                    else FailAt(x, M.NeedAnd(shown));
                    return null;
                }
                _p += andCount;
                var b = ParseValue("AND");
                if (_fatal) return null;
                return field is null ? new JsonObject() : Range(field, ft, shown, opStart, opEnd, a!, b!);
            }
            if (ot.Kind == TK.Ident && ot.Words is ["is"]) { Fail(M.IsWhat, ot.Start, ot.End); return null; }
            if (ot.Kind == TK.Ident && ot.Words is ["not"] or ["نه"]) { Fail(M.NotWhat, ot.Start, ot.End); return null; }
            if (ot.Kind == TK.End) Fail(M.NeedOperator(fieldName), text.Length, text.Length);
            else FailAt(ot, M.NeedOperatorNot(fieldName, ot.Raw));
            return null;
        }

        private Val? ParseValue(string after)
        {
            var t = Peek();
            switch (t.Kind)
            {
                case TK.Str:
                    _p++;
                    return new Val
                    {
                        Kind = VK.Str, Start = t.Start, End = t.End, Raw = t.Raw, Text = t.Value, Quoted = true, LiteralLead = t.LiteralLead, LiteralTrail = t.LiteralTrail,
                    };
                case TK.Num:
                    _p++;
                    return new Val { Kind = VK.Num, Start = t.Start, End = t.End, Raw = t.Raw, Text = t.Value };
                case TK.Date:
                    _p++;
                    return new Val { Kind = VK.Date, Start = t.Start, End = t.End, Raw = t.Raw, Text = t.Value, Day = t.Day };
                case TK.Rel:
                    _p++;
                    return new Val { Kind = VK.Rel, Start = t.Start, End = t.End, Raw = t.Raw, Text = t.Value, Amount = t.Amount, Unit = t.Unit };
                case TK.Ident when !IsReserved(t) && Match(OrderBy) == 0:
                {
                    if (Peek(1).Kind == TK.LParen) return ParseFunction();
                    _p++;
                    var word = t.Words.Length == 1 ? t.Words[0] : "";
                    var v = new Val { Start = t.Start, End = t.End, Raw = t.Raw, Text = t.Raw };
                    if (word is "true" or "بله" or "false" or "خیر") { v.Kind = VK.Bool; v.Bool = word is "true" or "بله"; return v; }
                    if (word is "empty" or "null" or "خالی") { v.Kind = VK.Empty; return v; }
                    if (t.Raw.StartsWith("user.", StringComparison.Ordinal) || t.Raw.StartsWith("env.", StringComparison.Ordinal))
                    {
                        if (!KnownRef(t.Raw)) Error(M.UnknownRef(t.Raw), t.Start, t.End);
                        v.Kind = VK.Ref;
                        return v;
                    }
                    v.Kind = VK.Str;
                    return v;
                }
                case TK.End:
                    Fail(M.NeedValue(after), text.Length, text.Length);
                    return null;
                default:
                    FailAt(t, M.NeedValueNot(after, t.Raw));
                    return null;
            }
        }

        private Val? ParseFunction()
        {
            var nameTok = Peek();
            var open = Peek(1);
            _p += 2;
            int? arg = null;
            var a = Peek();
            if (a.Kind == TK.Num)
            {
                if (a.Value.Contains('.') || a.Value.TrimStart('-').Length > 5) { Fail(M.FunctionArg(nameTok.Raw), a.Start, a.End); return null; }
                arg = int.Parse(a.Value, CultureInfo.InvariantCulture);
                _p++;
            }
            var close = Peek();
            if (close.Kind != TK.RParen)
            {
                if (close.Kind == TK.End) Fail(M.FunctionUnclosed(nameTok.Raw), nameTok.Start, open.End);
                else FailAt(close, M.FunctionArg(nameTok.Raw));
                return null;
            }
            _p++;
            var v = new Val { Kind = VK.Func, Start = nameTok.Start, End = close.End, Raw = text[nameTok.Start..close.End], Arg = arg };
            var key = nameTok.Words.Length == 1 ? nameTok.Words[0] : KeyNorm(nameTok.Raw);
            if (!Functions.TryGetValue(key, out var canonical))
            {
                Error(M.UnknownFunction(nameTok.Raw), nameTok.Start, nameTok.End);
                v.Name = "";
                return v;
            }
            v.Name = canonical;
            if (arg is not null && NoArgFunctions.Contains(canonical)) Error(M.FunctionNoArg(canonical), a.Start, a.End);
            return v;
        }

        private List<Val>? ParseList(string after)
        {
            var t = Peek();
            if (t.Kind == TK.Ident && Peek(1).Kind == TK.LParen)
            {
                var f = ParseFunction();
                return _fatal ? null : [f!];
            }
            if (t.Kind != TK.LParen)
            {
                if (t.Kind == TK.End) Fail(M.NeedList(after), text.Length, text.Length);
                else FailAt(t, M.NeedList(after));
                return null;
            }
            _p++;
            if (Peek().Kind == TK.RParen) { Fail(M.EmptyList, t.Start, Peek().End); return null; }
            var items = new List<Val>();
            var shown = t.Raw;
            while (true)
            {
                var v = ParseValue(shown);
                if (_fatal) return null;
                items.Add(v!);
                var s = Peek();
                if (s.Kind == TK.Comma) { _p++; shown = s.Raw; continue; }
                if (s.Kind == TK.RParen) { _p++; break; }
                if (s.Kind == TK.End) Fail(M.ListUnclosed, t.Start, t.End);
                else FailAt(s, M.ListSep(s.Raw));
                return null;
            }
            return items;
        }

        private List<RqlSort> ParseSort(string after)
        {
            var list = new List<RqlSort>();
            while (true)
            {
                var t = Peek();
                if (t.Kind == TK.End) { Fail(M.NeedSortField(after), text.Length, text.Length); return list; }
                if (t.Kind is not (TK.Ident or TK.Str) || IsReserved(t)) { FailAt(t, M.NeedField(t.Raw)); return list; }
                _p++;
                (t, var f) = FieldAt(t);
                if (f is not null && !f.Filterable) { Error(M.NotAllowed(f.Label), t.Start, t.End); f = null; }
                else if (f is not null && !Sortable(f)) { Error(M.NotSortable(f.Label), t.Start, t.End); f = null; }
                var dir = "asc";
                if (Match(Asc) is var a and > 0) _p += a;
                else if (Match(Desc) is var d and > 0) { _p += d; dir = "desc"; }
                if (f is not null) list.Add(new RqlSort(f.Key, dir));
                var c = Peek();
                if (c.Kind != TK.Comma) return list;
                _p++;
                after = c.Raw;
            }
        }

        // ---------------------------------------------------------------- fields

        /// <summary>A field by key, else by label (own fields before system $fields), else by key ignoring case.</summary>
        private (RqlField? Field, bool Ambiguous) Lookup(string name)
        {
            foreach (var f in fields) if (f.Key == name) return (f, false);
            var nk = KeyNorm(name);
            var byLabel = fields.Where((_, i) => _labels[i] == nk).ToList();
            var own = byLabel.Where(f => !f.Key.StartsWith('$')).ToList();
            if (own.Count > 1) return (null, true);
            if (own.Count == 1) return (own[0], false);
            if (byLabel.Count > 0) return (byLabel[0], false);
            var i = Array.IndexOf(_keys, nk);
            return (i >= 0 ? fields[i] : null, false);
        }

        private RqlField? Resolve(string name, Tok at)
        {
            var (field, ambiguous) = Lookup(name);
            if (field is not null) return field;
            if (ambiguous) Error(M.AmbiguousField(name), at.Start, at.End);
            else Error(Hint(name, KeyNorm(name)) is { } hint ? M.UnknownFieldHint(name, hint) : M.UnknownField(name), at.Start, at.End);
            return null;
        }

        private bool BeginsLabel(string nk) => _labels.Any(l => l.StartsWith(nk + " ", StringComparison.Ordinal));

        /// <summary>
        /// The field at a field position (its first token already taken): a key or a label — also a label of several words
        /// written without quotes (تاریخ ثبت): the words that follow are joined while they begin a label, and the longest
        /// label they form wins (a one-word field is never followed by another plain word).
        /// </summary>
        private (Tok Tok, RqlField? Field) FieldAt(Tok first)
        {
            var name = first.Kind == TK.Str ? first.Value : first.Raw;
            if (first.Kind == TK.Ident && BeginsLabel(KeyNorm(name)))
            {
                var best = -1;
                (RqlField? Field, bool Ambiguous) found = (null, false);
                for (var k = 0; k < 4; k++)
                {
                    var next = Peek(k);
                    if (next.Kind != TK.Ident) break;
                    var joined = text[first.Start..next.End];
                    var look = Lookup(joined);
                    if (look.Field is not null || look.Ambiguous) { best = k; found = look; }
                    if (!BeginsLabel(KeyNorm(joined))) break;
                }
                if (best >= 0)
                {
                    var end = Peek(best).End;
                    _p += best + 1;
                    var raw = text[first.Start..end];
                    var tok = new Tok { Kind = TK.Ident, Start = first.Start, End = end, Raw = raw, Value = raw, Words = KeyNorm(raw).Split(' ') };
                    if (found.Ambiguous) Error(M.AmbiguousField(raw), tok.Start, tok.End);
                    return (tok, found.Field);
                }
            }
            return (first, Resolve(name, first));
        }

        /// <summary>The field a misspelt name is closest to — among the fields the person may search on, so that a hidden or
        /// sensitive field is never named.</summary>
        private string? Hint(string name, string nk)
        {
            var max = nk.Length <= 4 ? 1 : 2;
            RqlField? best = null;
            var bestDistance = int.MaxValue;
            for (var i = 0; i < fields.Count; i++)
            {
                if (!fields[i].Filterable) continue;
                foreach (var candidate in new[] { _labels[i], _keys[i] })
                {
                    if (Math.Abs(candidate.Length - nk.Length) > max) continue; // further than max whatever the letters
                    var d = Distance(nk, candidate);
                    if (d < bestDistance) { bestDistance = d; best = fields[i]; }
                }
            }
            return best is not null && bestDistance <= max ? best.Label : null;
        }

        private static int Distance(string a, string b)
        {
            var prev = new int[b.Length + 1];
            var cur = new int[b.Length + 1];
            for (var j = 0; j <= b.Length; j++) prev[j] = j;
            for (var i = 1; i <= a.Length; i++)
            {
                cur[0] = i;
                for (var j = 1; j <= b.Length; j++)
                    cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                (prev, cur) = (cur, prev);
            }
            return prev[b.Length];
        }

        private bool Usable(RqlField f, Tok at)
        {
            if (!f.Filterable) { Error(M.NotAllowed(f.Label), at.Start, at.End); return false; }
            if (Family(f.Type) == "none") { Error(M.NotSearchable(f.Label), at.Start, at.End); return false; }
            return true;
        }

        // ---------------------------------------------------------------- compilation

        private static string OpName(string op) => op switch
        {
            "=" => "eq", "!=" => "ne", ">" => "gt", ">=" => "gte", "<" => "lt", "<=" => "lte", "~" => "contains", _ => "ncontains",
        };

        private JsonNode Compare(RqlField f, Tok ft, string op, string opShown, Tok ot, Val v)
        {
            if (!Usable(f, ft)) return new JsonObject();
            var fam = Family(f.Type);
            var label = f.Label;
            var ordering = op is ">" or ">=" or "<" or "<=";
            var like = op is "~" or "!~";
            JsonNode OpError() => Err(M.OpNotFor(opShown, label), ot.Start, ot.End);

            // operators each family accepts
            var allowed = fam switch
            {
                "text" => true,
                "number" or "date" or "datetime" => !like,
                "multi" or "users" => !ordering,
                _ => op is "=" or "!=",
            };
            if (!allowed) return OpError();
            var jop = fam is "multi" or "users" ? (op is "=" or "~" ? "contains" : "ncontains") : OpName(op);

            if (v.Kind == VK.Empty)
            {
                if (op == "=") return Bare(f.Key, "empty");
                if (op == "!=") return Bare(f.Key, "notEmpty");
                return OpError();
            }
            // a quoted text of spaces only is no value: = « » is IS EMPTY for fields of text, options, people, groups and units
            // (never an option or a name to look up)
            if (v.Kind == VK.Str && v.Quoted && op is "=" or "!=" && fam is not ("number" or "date" or "datetime" or "bool") && TrimSpace(v.Text).Length == 0)
                return Bare(f.Key, op == "=" ? "empty" : "notEmpty");
            if (v.Kind == VK.Ref) return RefLeaf(f.Key, jop, v.Text);
            if (v.Kind == VK.Func && v.Name == "") return new JsonObject();
            if (v.Kind == VK.Func && fam is not ("date" or "datetime" or "user" or "users" or "group" or "unit"))
                return Err(M.FunctionNotFor(v.Name, label), v.Start, v.End);

            switch (fam)
            {
                case "text":
                {
                    if (v.Kind == VK.Str && !v.Quoted) return Err(M.Quote(v.Raw), v.Start, v.End);
                    string? s = v.Kind switch { VK.Str => v.Text, VK.Num => v.Text, VK.Date => v.Text, _ => null };
                    if (s is null) return Err(M.BadValue(label, v.Raw), v.Start, v.End);
                    if (like)
                    {
                        // a star at the start or the end is a wildcard (starts / ends with), unless written \* in "…"
                        var lead = s.StartsWith('*') && !v.LiteralLead;
                        var core = lead ? s[1..] : s;
                        var trail = core.EndsWith('*') && !v.LiteralTrail;
                        if (trail) core = core[..^1];
                        if (TrimSpace(core).Length == 0) return Err(M.EmptyText, v.Start, v.End);
                        var kind = lead && !trail ? "endsWith" : !lead && trail ? "startsWith" : "contains";
                        if (kind == "contains") return Leaf(f.Key, jop, core);
                        var leaf = Leaf(f.Key, kind, core);
                        return op == "~" ? leaf : NotOf(leaf);
                    }
                    // a text of spaces only is no value: = « » is IS EMPTY (the way SQL reads a blank value), never a literal
                    if (TrimSpace(s).Length == 0)
                    {
                        if (op == "=") return Bare(f.Key, "empty");
                        if (op == "!=") return Bare(f.Key, "notEmpty");
                        return Err(M.EmptyText, v.Start, v.End);
                    }
                    return Leaf(f.Key, jop, s);
                }
                case "number":
                {
                    var canonical = v.Kind == VK.Num ? v.Text : v.Kind == VK.Str ? NumberText(v.Text) : null;
                    if (canonical is null) return Err(M.NotNumber(label, v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End);
                    return NumberNode(canonical) is { } number ? Leaf(f.Key, jop, number) : Err(M.LongNumber(v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End);
                }
                case "choice":
                case "multi":
                {
                    if (v.Kind is not (VK.Str or VK.Num)) return Err(M.NotOption(v.Raw, label), v.Start, v.End);
                    var value = Option(f, v);
                    return value is null ? new JsonObject() : Leaf(f.Key, jop, value);
                }
                case "bool":
                {
                    bool? b = v.Kind == VK.Bool ? v.Bool : null;
                    if (v.Kind == VK.Str && v.Quoted)
                        b = KeyNorm(v.Text) switch { "true" or "بله" => true, "false" or "خیر" => false, _ => null };
                    if (b is null) return Err(M.NotBool(label, v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End);
                    return Leaf(f.Key, jop, b.Value);
                }
                case "date":
                case "datetime":
                    return Temporal(f, fam, op, jop, v);
                case "user":
                case "users":
                case "group":
                case "unit":
                {
                    if (v.Kind == VK.Func)
                    {
                        var negate = op is "!=" or "!~";
                        JsonNode? leaf = (fam, v.Name) switch
                        {
                            ("user", "currentUser") => Bare(f.Key, "isMe"),
                            ("users", "currentUser") => RefLeaf(f.Key, jop, "user.id"),
                            ("group", "myGroups") => Bare(f.Key, "inMyGroups"),
                            ("unit", "myUnit") => Bare(f.Key, "inMyUnit"),
                            ("unit", "myUnitTree") => Bare(f.Key, "inMyUnitTree"),
                            _ => null,
                        };
                        if (leaf is null) return Err(M.FunctionNotFor(v.Name, label), v.Start, v.End);
                        return fam == "users" || !negate ? leaf : NotOf(leaf);
                    }
                    if (v.Kind is not (VK.Str or VK.Num)) return Err(M.BadValue(label, v.Raw), v.Start, v.End);
                    return Leaf(f.Key, jop, Principal(fam is "user" or "users" ? "user" : fam, v));
                }
            }
            return Err(M.NotSearchable(label), ft.Start, ft.End);
        }

        private string? Option(RqlField f, Val v)
        {
            var text = v.Text;
            if (f.Options is not { Count: > 0 } options)
            {
                if (v.Kind == VK.Str && !v.Quoted) { Error(M.Quote(v.Raw), v.Start, v.End); return null; }
                return text;
            }
            foreach (var o in options) if (o.Value == text) return o.Value;
            var nk = KeyNorm(text);
            foreach (var o in options) if (KeyNorm(o.Label) == nk) return o.Value;
            foreach (var o in options) if (KeyNorm(o.Value) == nk) return o.Value;
            Error(M.NotOption(text, f.Label), v.Start, v.End);
            return null;
        }

        private string Principal(string kind, Val v)
        {
            var text = TrimSpace(v.Text);
            if (GuidRx.IsMatch(text)) return text.ToLowerInvariant();
            _names.Add(new RqlName(kind, text, v.Start, v.End));
            if (opt.ResolveName is null) return text;
            var (id, error) = opt.ResolveName(kind, text);
            if (id is not null) return id;
            Error(error ?? M.NameNotFound(kind, text), v.Start, v.End);
            return text;
        }

        // ---------------------------------------------------------------- dates

        private string Now => Instant(new DateTime(opt.NowUtc.Ticks - opt.NowUtc.Ticks % TimeSpan.TicksPerSecond, DateTimeKind.Utc));

        /// <summary>A relative date (-7d, -3m …): null when it falls outside the years dates may name.</summary>
        private Day? RelDay(Val v)
        {
            switch (v.Unit)
            {
                case 'd': return Bounded(_today.Add(v.Amount));
                case 'w': return Bounded(_today.Add(v.Amount * 7));
                default:
                {
                    var (y, m, d) = ToJalali(_today);
                    var (ny, nm) = AddMonths(y, m, v.Unit == 'm' ? v.Amount : v.Amount * 12);
                    return JalaliDay(ny, nm, d);
                }
            }
        }

        /// <summary>The day of a date function: null when it falls outside the years dates may name.</summary>
        private Day? FunctionDay(Val v)
        {
            var n = v.Arg ?? 0;
            var (y, m, _) = ToJalali(_today);
            switch (v.Name)
            {
                case "today": return Bounded(_today.Add(n));
                case "startOfWeek": return Bounded(_today.Add(-_today.DaysSinceSaturday + 7 * n));
                case "endOfWeek": return Bounded(_today.Add(-_today.DaysSinceSaturday + 7 * n + 6));
                case "startOfMonth": { var (ny, nm) = AddMonths(y, m, n); return JalaliDay(ny, nm, 1); }
                case "endOfMonth": { var (ny, nm) = AddMonths(y, m, n); return JalaliDay(ny, nm, 31); }
                case "startOfYear": return JalaliDay(y + n, 1, 1);
                default: return JalaliDay(y + n, 12, 30); // endOfYear
            }
        }

        /// <summary>A date value as a day or an instant (null = not a date; the error is reported).</summary>
        private (Day? Day, string? Instant, bool Ok) DateValue(RqlField f, Val v)
        {
            switch (v.Kind)
            {
                case VK.Date: return (v.Day, null, true);
                case VK.Rel:
                    if (RelDay(v) is { } rd) return (rd, null, true);
                    Error(M.FarDate(v.Raw), v.Start, v.End);
                    return (null, null, false);
                case VK.Func:
                    if (v.Name == "now") return (null, Now, true);
                    if (!DayFunctions.Contains(v.Name))
                    {
                        Error(M.FunctionNotFor(v.Name, f.Label), v.Start, v.End);
                        return (null, null, false);
                    }
                    if (FunctionDay(v) is { } fd) return (fd, null, true);
                    Error(M.FarDate(v.Raw), v.Start, v.End);
                    return (null, null, false);
                case VK.Str when v.Quoted:
                {
                    var (day, instant) = DateText(v.Text);
                    if (day is not null || instant is not null) return (day, instant, true);
                    Error(M.NotDate(f.Label, v.Text), v.Start, v.End);
                    return (null, null, false);
                }
                default:
                    Error(M.NotDate(f.Label, v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End);
                    return (null, null, false);
            }
        }

        private JsonNode Temporal(RqlField f, string fam, string op, string jop, Val v)
        {
            var ordering = op is ">" or ">=" or "<" or "<=";
            var after = op is ">" or ">=";
            // rolling windows stay relative: withinLastDays / olderThanDays (now() and -Nd / -Nw on instants)
            if (ordering && v.Kind == VK.Func && v.Name == "now")
                return Leaf(f.Key, after ? "withinLastDays" : "olderThanDays", JsonValue.Create(0));
            if (ordering && fam == "datetime" && v.Kind == VK.Rel && v.Unit is 'd' or 'w')
                return Leaf(f.Key, after ? "withinLastDays" : "olderThanDays", JsonValue.Create(-v.Amount * (v.Unit == 'w' ? 7 : 1)));
            var (day, instant, ok) = DateValue(f, v);
            if (!ok) return new JsonObject();
            if (instant is not null) return Leaf(f.Key, jop, instant);
            var d = day!.Value;
            if (fam == "date") return Leaf(f.Key, jop, d.Iso);
            // a day against instants: the Tehran day from its midnight to the next
            var start = d.Start;
            var next = d.Add(1).Start;
            return op switch
            {
                "=" => DayRange(f.Key, start, next),
                "!=" => NotOf(DayRange(f.Key, start, next)),
                ">" => Leaf(f.Key, "gte", next),
                ">=" => Leaf(f.Key, "gte", start),
                "<" => Leaf(f.Key, "lt", start),
                _ => Leaf(f.Key, "lt", next),
            };
        }

        private static JsonNode DayRange(string key, string start, string next) =>
            new JsonObject { ["all"] = new JsonArray(Leaf(key, "gte", start), Leaf(key, "lt", next)) };

        private JsonNode InList(RqlField f, Tok ft, string shown, int opStart, int opEnd, List<Val> items, bool negate)
        {
            if (!Usable(f, ft)) return new JsonObject();
            var fam = Family(f.Type);
            var opTok = new Tok { Start = opStart, End = opEnd, Raw = shown };
            var mergeable = fam is "text" or "number" or "choice" or "user" or "group" or "unit";
            var values = new JsonArray();
            var others = new List<JsonNode>();
            foreach (var v in items)
            {
                // «IN (1,500,000)» reads as 1, 500 and 000: a number item with a leading zero is no amount anybody writes
                if (fam == "number" && v.Kind == VK.Num && LeadingZero(v.Raw)) { Error(M.ListZero(v.Raw), v.Start, v.End); continue; }
                var leaf = Compare(f, ft, "=", shown, opTok, v);
                if (mergeable && leaf is JsonObject { Count: 3 } o && (string?)o["op"] == "eq" && o.ContainsKey("value"))
                    values.Add(o["value"]!.DeepClone());
                else others.Add(leaf);
            }
            var nodes = new List<JsonNode>();
            if (values.Count > 0) nodes.Add(Leaf(f.Key, "in", values));
            nodes.AddRange(others);
            var result = nodes.Count == 1 ? nodes[0] : Group("any", nodes);
            return negate ? Negate(result) : result;
        }

        private static JsonNode Negate(JsonNode n)
        {
            if (n is JsonObject o && o.ContainsKey("field"))
            {
                var op = (string?)o["op"];
                if (op is "in" or "contains")
                {
                    var copy = (JsonObject)o.DeepClone();
                    copy["op"] = op == "in" ? "nin" : "ncontains";
                    return copy;
                }
                return NotOf(n);
            }
            if (n is JsonObject g && g["any"] is JsonArray any && any.All(x => x is JsonObject leaf && (string?)leaf["op"] == "contains"))
            {
                var all = new JsonArray();
                foreach (var x in any)
                {
                    var copy = (JsonObject)x!.DeepClone();
                    copy["op"] = "ncontains";
                    all.Add(copy);
                }
                return new JsonObject { ["all"] = all };
            }
            return NotOf(n);
        }

        private JsonNode Range(RqlField f, Tok ft, string shown, int opStart, int opEnd, Val a, Val b)
        {
            if (!Usable(f, ft)) return new JsonObject();
            var fam = Family(f.Type);
            if (fam is not ("number" or "text" or "date" or "datetime")) return Err(M.OpNotFor(shown, f.Label), opStart, opEnd);
            foreach (var v in new[] { a, b })
                if (v.Kind is VK.Ref or VK.Empty) return Err(M.BadValue(f.Label, v.Raw), v.Start, v.End);
            if (fam is "number" or "text")
            {
                var x = fam == "number" ? RangeNumber(f, a) : RangeText(f, a);
                var y = fam == "number" ? RangeNumber(f, b) : RangeText(f, b);
                if (x is null || y is null) return new JsonObject();
                return Leaf(f.Key, "between", new JsonArray(x, y));
            }
            var (d1, i1, ok1) = DateValue(f, a);
            var (d2, i2, ok2) = DateValue(f, b);
            if (!ok1 || !ok2) return new JsonObject();
            if (fam == "date")
                return Leaf(f.Key, "between", new JsonArray(i1 ?? d1!.Value.Iso, i2 ?? d2!.Value.Iso));
            if (i1 is not null && i2 is not null) return Leaf(f.Key, "between", new JsonArray(i1, i2));
            var lower = Leaf(f.Key, "gte", i1 ?? d1!.Value.Start);
            var upper = i2 is not null ? Leaf(f.Key, "lte", i2) : Leaf(f.Key, "lt", d2!.Value.Add(1).Start);
            return new JsonObject { ["all"] = new JsonArray(lower, upper) };
        }

        private JsonNode? RangeNumber(RqlField f, Val v)
        {
            if (v.Kind == VK.Func) { Error(M.FunctionNotFor(v.Name, f.Label), v.Start, v.End); return null; }
            var canonical = v.Kind == VK.Num ? v.Text : v.Kind == VK.Str ? NumberText(v.Text) : null;
            if (canonical is null) { Error(M.NotNumber(f.Label, v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End); return null; }
            if (NumberNode(canonical) is { } number) return number;
            Error(M.LongNumber(v.Kind == VK.Str ? v.Text : v.Raw), v.Start, v.End);
            return null;
        }

        private JsonNode? RangeText(RqlField f, Val v)
        {
            if (v.Kind == VK.Func) { Error(M.FunctionNotFor(v.Name, f.Label), v.Start, v.End); return null; }
            if (v.Kind == VK.Str && !v.Quoted) { Error(M.Quote(v.Raw), v.Start, v.End); return null; }
            if (v.Kind is VK.Str or VK.Num or VK.Date) return JsonValue.Create(v.Text);
            Error(M.BadValue(f.Label, v.Raw), v.Start, v.End);
            return null;
        }
    }

    // ================================================================== formatter

    private sealed class Formatter(IReadOnlyList<RqlField> fields, RqlFormatOptions opt)
    {
        private string Kw(string en, string fa) => opt.Persian ? fa : en;
        private string Sep => opt.Persian ? "، " : ", ";

        public string Node(JsonNode? n)
        {
            if (n is not JsonObject o) return "";
            if (o["all"] is JsonArray all)
                return string.Join(Kw(" AND ", " و "), all.Select(x => IsGroup(x, "any") ? "(" + Node(x) + ")" : Node(x)).Where(s => s.Length > 0));
            if (o["any"] is JsonArray any)
                return string.Join(Kw(" OR ", " یا "), any.Select(x => IsGroup(x, "all") ? "(" + Node(x) + ")" : Node(x)).Where(s => s.Length > 0));
            if (o.ContainsKey("not"))
            {
                var inner = Node(o["not"]);
                if (inner.Length == 0) return "";
                return Kw("NOT ", "نه ") + (IsGroup(o["not"], "all") || IsGroup(o["not"], "any") ? "(" + inner + ")" : inner);
            }
            return Leaf(o);
        }

        private static bool IsGroup(JsonNode? n, string kind) => n is JsonObject o && o[kind] is JsonArray { Count: > 1 };

        public string Sort(IReadOnlyList<RqlSort> sort) =>
            Kw("ORDER BY ", "مرتب بر اساس ") + string.Join(Sep, sort.Select(s =>
                FieldName(s.Field) + " " + (s.Dir == "desc" ? Kw("DESC", "نزولی") : Kw("ASC", "صعودی"))));

        private RqlField? FieldOf(string key) => fields.FirstOrDefault(f => f.Key == key);

        /// <summary>The label when it reads back as the same field (keys win over labels, own fields over system ones), else the key.</summary>
        private string FieldName(string key)
        {
            var f = FieldOf(key);
            if (f is not null && !opt.UseKeys && ResolveLabel(f.Label)?.Key == key) return Name(f.Label);
            return Name(key);
        }

        private readonly string[] _labels = [.. fields.Select(f => KeyNorm(f.Label))];

        private RqlField? ResolveLabel(string name)
        {
            foreach (var f in fields) if (f.Key == name) return f;
            var nk = KeyNorm(name);
            var byLabel = fields.Where((_, i) => _labels[i] == nk).ToList();
            var own = byLabel.Where(f => !f.Key.StartsWith('$')).ToList();
            if (own.Count > 1) return null;
            if (own.Count == 1) return own[0];
            return byLabel.FirstOrDefault();
        }

        private static string Name(string s) => BareSafe(s) ? s : Quote(s);

        private static bool BareSafe(string s)
        {
            if (s.Length == 0 || !IsIdentStart(s[0]) || s.Skip(1).Any(c => !IsIdentPart(c)) || s.EndsWith(Zwnj)) return false;
            if (s.StartsWith("user.", StringComparison.Ordinal) || s.StartsWith("env.", StringComparison.Ordinal)) return false;
            return !KeyNorm(s).Split(' ').Any(w => KeywordWords.Contains(w)) && !Functions.ContainsKey(KeyNorm(s));
        }

        public static string Quote(string s) =>
            s.Contains('«') || s.Contains('»') ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : "«" + s + "»";

        /// <summary>The text of ~ (contains, or starts / ends with when <paramref name="wildLead"/> / <paramref name="wildTrail"/>):
        /// a star at the value's own start or end is written \* in "…", so it reads back as a star, not as a wildcard.</summary>
        private static string Like(string value, bool wildLead, bool wildTrail)
        {
            if (!value.StartsWith('*') && !value.EndsWith('*')) return Quote((wildLead ? "*" : "") + value + (wildTrail ? "*" : ""));
            var sb = new StringBuilder("\"");
            if (wildLead) sb.Append('*');
            for (var i = 0; i < value.Length; i++)
            {
                var ch = value[i];
                if (ch is '\\' or '"' || ch == '*' && (i == 0 || i == value.Length - 1)) sb.Append('\\');
                sb.Append(ch);
            }
            if (wildTrail) sb.Append('*');
            return sb.Append('"').ToString();
        }

        private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        private string Leaf(JsonObject o)
        {
            var key = Text(o["field"]) ?? "";
            var op = Text(o["op"]) ?? "eq";
            var f = FieldOf(key);
            var fam = f is null ? "" : Family(f.Type);
            var name = FieldName(key);
            if (Text(o["ref"]) is { } path)
            {
                // «~ currentUser()» only where the parser reads it back as user.id: a field of several users
                var refText = path == "user.id" && op is "contains" or "ncontains" && fam == "users" ? "currentUser()" : path;
                return $"{name} {Symbol(op)} {refText}";
            }
            var value = o["value"];
            switch (op)
            {
                case "empty": return name + Kw(" IS EMPTY", " خالی است");
                case "notEmpty": return name + Kw(" IS NOT EMPTY", " خالی نیست");
                case "isMe": return name + " = currentUser()";
                case "inMyGroups": return name + Kw(" IN ", " در ") + "myGroups()";
                case "inMyUnit": return name + " = myUnit()";
                case "inMyUnitTree": return name + Kw(" IN ", " در ") + "myUnitTree()";
                case "withinLastDays": return $"{name} >= {Relative(value)}";
                case "olderThanDays": return $"{name} < {Relative(value)}";
                case "in":
                case "nin":
                {
                    var items = value is JsonArray a ? a.ToList() : [value];
                    return name + (op == "in" ? Kw(" IN ", " در ") : Kw(" NOT IN ", " نه در ")) + "(" + string.Join(Sep, items.Select(x => Value(f, fam, x, "eq"))) + ")";
                }
                case "between":
                {
                    var items = value as JsonArray;
                    var a = items is { Count: > 0 } ? items[0] : null;
                    var b = items is { Count: > 1 } ? items[1] : null;
                    return $"{name} {Kw("BETWEEN", "بین")} {Value(f, fam, a, "between")} {Kw("AND", "و")} {Value(f, fam, b, "between")}";
                }
                case "startsWith": return $"{name} ~ {Like(ConditionEvaluator.Str(value), false, true)}";
                case "endsWith": return $"{name} ~ {Like(ConditionEvaluator.Str(value), true, false)}";
                case "eq" or "ne" when Blank(value):
                    return name + (op == "eq" ? Kw(" IS EMPTY", " خالی است") : Kw(" IS NOT EMPTY", " خالی نیست"));
                case "contains" or "ncontains" or "eq" or "ne" or "gt" or "gte" or "lt" or "lte":
                    return $"{name} {Symbol(op)} {Value(f, fam, value, op)}";
                default:
                    return $"{name} {op} {Value(f, fam, value, op)}";
            }
        }

        private static string Symbol(string op) => op switch
        {
            "eq" => "=", "ne" => "!=", "gt" => ">", "gte" => ">=", "lt" => "<", "lte" => "<=", "contains" => "~", "ncontains" => "!~", _ => op,
        };

        /// <summary>A rolling window of days as a relative date (-7d; weeks when the days need more than five digits).</summary>
        private static string Relative(JsonNode? value)
        {
            var n = ConditionEvaluator.Num(value) ?? 0;
            if (n == 0) return "now()";
            var days = Math.Abs(n);
            var text = days > 99999 && days % 7 == 0 ? NumberString(days / 7) + "w" : NumberString(days) + "d";
            return (n > 0 ? "-" : "+") + text;
        }

        private string Value(RqlField? f, string fam, JsonNode? v, string op)
        {
            if (v is null) return "EMPTY";
            var isString = v is JsonValue sv && sv.GetValueKind() == JsonValueKind.String;
            var s = ConditionEvaluator.Str(v);
            switch (fam)
            {
                case "number":
                    if (!isString && ConditionEvaluator.Num(v) is { } num) return NumberString(num);
                    return NumberText(s) is { } t ? CanonicalNumber(t) : Quote(s);
                case "bool":
                    return s is "true" or "false" ? s : Quote(s);
                case "choice":
                case "multi":
                    return Quote(OptionLabel(f!, s) ?? s);
                case "date":
                    return DayText(s) ?? Quote(s);
                case "datetime":
                {
                    if (op is "gte" or "lt" && MidnightDay(s) is { } day) return day;
                    if (DayText(s) is { } plain && !s.Contains('T')) return plain;
                    return Quote(s);
                }
                case "user":
                case "users":
                case "group":
                case "unit":
                    return Quote(opt.NameOf?.Invoke(fam is "users" ? "user" : fam, s) ?? s);
                case "text":
                    return op is "contains" or "ncontains" ? Like(s, false, false) : Quote(s);
                default:
                    if (!isString && v is JsonValue jv && jv.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return s;
                    if (!isString && ConditionEvaluator.Num(v) is { } x) return NumberString(x);
                    return Quote(s);
            }
        }

        private string? OptionLabel(RqlField f, string value)
        {
            if (f.Options is not { Count: > 0 } options) return null;
            var option = options.FirstOrDefault(o => o.Value == value);
            if (option is null) return null;
            if (options.Any(o => o.Value == option.Label && o.Value != value)) return null;
            var nk = KeyNorm(option.Label);
            return options.First(o => o.Value == option.Value || KeyNorm(o.Label) == nk) == option ? option.Label : null;
        }

        /// <summary>A date-only value (ISO or Jalali) written as a day (<see cref="WrittenDay"/>).</summary>
        private static string? DayText(string s)
        {
            var m = DayRx.Match(TrimSpace(Latin(s)));
            if (!m.Success) return null;
            int y = int.Parse(m.Groups[1].Value), mo = int.Parse(m.Groups[2].Value), d = int.Parse(m.Groups[3].Value);
            var day = ValidDate(y, mo, d);
            return day is null ? null : WrittenDay(day.Value);
        }

        /// <summary>A day as RQL reads it back: Jalali in the years 1200–1600, else ISO (Gregorian 1700–2999).</summary>
        private static string WrittenDay(Day day)
        {
            var (jy, jm, jd) = ToJalali(day);
            return jy is >= 1200 and <= 1600 ? $"{jy:0000}/{jm:00}/{jd:00}" : day.Iso;
        }

        /// <summary>An instant that starts a Tehran day (its midnight, or 01:00 on a day whose midnight the clocks skipped),
        /// written as that day.</summary>
        private static string? MidnightDay(string s)
        {
            // the parser's own instants as they are (the start of 1700-01-01 in Tehran is in 1699), others through DateText
            var instant = CanonicalInstantRx.IsMatch(s) ? s : DateText(s).Instant;
            if (instant is null || !DateTime.TryParseExact(instant, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var utc)) return null;
            var local = Jalali.ToTehran(utc);
            var day = new Day(local.Year, local.Month, local.Day);
            if (day.Start != instant) return null;
            return WrittenDay(day);
        }
    }
}
