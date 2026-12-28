using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Persian;

namespace Raval.Core.Conditions;

/// <summary>
/// One JSON condition language for access rules (ABAC, row filters), list views, report filters, dynamic groups
/// and simple gateway conditions. Shape:
/// <code>
///   { "all": [ ... ] } | { "any": [ ... ] } | { "not": { ... } }
///   { "field": "amount", "op": "gt", "value": 1000 }
///   { "field": "branch", "op": "eq", "ref": "user.attributes.branch" }
/// </code>
/// Operators: eq ne gt gte lt lte in nin contains ncontains startsWith endsWith empty notEmpty between
/// isMe inMyGroups inMyUnit inMyUnitTree withinLastDays olderThanDays inCidr.
/// Refs: user.id, user.username, user.title, user.employeeNo, user.managerId, user.orgUnitId, user.orgUnitPath, user.groups, user.roles, user.attributes.X,
/// env.now, env.today, env.hour, env.weekday (0 = Saturday), env.ip.
/// Arrays (tags, multi-selects, a grid's rows, a variable holding a list) hold values: eq, in and contains ask whether one
/// is held, ne, nin and ncontains whether none is («هیچ‌کدام از [محرمانه]» on tags leaves the records tagged so out) — a row
/// (an object, or its JSON text: a grid's row) as a JSON value, numbers exactly, as jsonb compares them (a row jsonb cannot
/// hold is held by none), other values as eq compares them without dates; an empty array is a blank value. An array orders
/// against nothing and is no date and no text (startsWith, endsWith never hold for it). An object is a row: it equals the
/// same row, holds nothing, orders against nothing. A text that is the JSON of an array holds rows as the array does and,
/// when the array is not empty, is no single value: it equals nothing. Several values given as the value (an array literal
/// or ref, or such a text) are no end of a range either: nothing orders against them.
/// Dates: a value stored as an ISO date or instant (2025-09-23, 2025-09-23T08:00:00Z; <see cref="ConditionEvaluator.StoredDate"/>)
/// compares with a date literal — ISO, or Jalali as people type it (1404/07/01, ۱۴۰۴/۰۷/۰۱, 1404/07/01 08:30) — as instants,
/// a Jalali day being its Tehran day from midnight to midnight ("&lt;= 1404/07/01" holds all through that day), and with
/// nothing else (2025/10/02, 10/2/2025, 1404/12/30 are no date: a stored date neither equals nor orders against them), as a
/// date column in SQL. withinLastDays and olderThanDays ask it of stored dates only.
/// Numbers: exact (<see cref="ConditionEvaluator.Number"/>, PostgreSQL's numeric). A JSON number (a literal, a ref's value,
/// a variable) equals a number or text holding that number ("0123" is 123) and nothing else, and orders against numbers only;
/// text holding a number orders against a number as a number, other text as text.
/// Yes/no values compare as their text, true or false.
/// Networks: inCidr asks whether a text holds an IP address (env.ip, a field) in one of the networks given — a text such
/// as 10.20.0.0/16 or 2001:db8::/32 (an address alone: that address), or a list of them —, both read by one grammar
/// (<see cref="Security.Networks"/>; SQL core.cond_inet): Persian digits are digits, ::ffff:10.20.0.5 is 10.20.0.5, a
/// network's bits after its prefix are cleared; a value that is no address (a number, a list, "10.20") is in no network
/// and a network that cannot be read holds nothing.
/// <see cref="ConditionEvaluator"/> evaluates it in memory and <see cref="ConditionSql"/> compiles it to SQL;
/// tests keep both equal (tests/ConditionTests.cs). The web app has the same evaluator (web/src/lib/conditions.ts).
/// </summary>
public static class Condition
{
    public static readonly string[] Operators =
    [
        "eq", "ne", "gt", "gte", "lt", "lte", "in", "nin", "contains", "ncontains", "startsWith", "endsWith",
        "empty", "notEmpty", "between", "isMe", "inMyGroups", "inMyUnit", "inMyUnitTree", "withinLastDays", "olderThanDays",
        "inCidr",
    ];

    public static bool IsEmpty(JsonNode? c) =>
        c is null || c is JsonObject o && o.Count == 0 ||
        c is JsonObject g && (g["all"] is JsonArray { Count: 0 } || g["any"] is JsonArray { Count: 0 }) && g.Count == 1;

    /// <summary>Structural validation; returns error messages (empty = valid).</summary>
    public static List<string> Validate(JsonNode? c, Func<string, bool>? fieldExists = null)
    {
        var errors = new List<string>();
        Walk(c, errors, fieldExists, 0);
        return errors;
    }

    private static void Walk(JsonNode? c, List<string> errors, Func<string, bool>? fieldExists, int depth)
    {
        if (c is null) return;
        if (depth > 20) { errors.Add("شرط بیش از حد تودرتو است."); return; }
        if (c is not JsonObject o) { errors.Add("شرط باید یک شیء باشد."); return; }
        if (o["all"] is JsonArray all) { foreach (var x in all) Walk(x, errors, fieldExists, depth + 1); return; }
        if (o["any"] is JsonArray any) { foreach (var x in any) Walk(x, errors, fieldExists, depth + 1); return; }
        if (o.ContainsKey("not")) { Walk(o["not"], errors, fieldExists, depth + 1); return; }
        var field = o["field"]?.GetValue<string>();
        var op = o["op"]?.GetValue<string>();
        if (string.IsNullOrEmpty(field)) errors.Add("فیلد شرط مشخص نیست.");
        else if (fieldExists is not null && !fieldExists(field)) errors.Add($"فیلد «{field}» وجود ندارد.");
        if (string.IsNullOrEmpty(op) || !Operators.Contains(op)) errors.Add($"عملگر «{op}» شناخته نیست.");
        // nothing orders against several values (ConditionEvaluator.Orderable): such a comparison never holds — a deny that
        // orders against a list would never deny — so it is refused where it can be seen, a list given as the value (or an
        // end of «بین») and a ref that is always a list; a person's attribute holding a list is only known when evaluated
        else if (op is "gt" or "gte" or "lt" or "lte" or "between")
        {
            var values = op == "between" ? (o["value"] as JsonArray)?.ToArray() ?? [] : [o["value"]];
            if (values.Any(ConditionEvaluator.Several)
                || op != "between" && o["ref"] is JsonValue r && r.GetValueKind() == JsonValueKind.String && r.GetValue<string>() is "user.groups" or "user.roles" or "user.orgUnitPath")
                errors.Add($"شرط «{field}» با چند مقدار مقایسهٔ بزرگ‌تر/کوچک‌تری دارد که هرگز برقرار نیست؛ یک مقدار بدهید.");
        }
        // the networks given (a ref is known only when evaluated): none, or one that cannot be read, holds no address — a
        // deny on «not in these networks» would deny everyone
        else if (op == "inCidr" && o["ref"] is null)
        {
            var given = o["value"] is JsonArray list ? list.ToArray() : o["value"] is null ? [] : [o["value"]];
            if (given.Length == 0) errors.Add($"شرط «{field}» «در شبکهٔ» هیچ شبکه‌ای ندارد؛ دست‌کم یک نشانی یا بازه (مثل 10.20.0.0/16) بدهید.");
            foreach (var g in given)
                if (g is not JsonValue v || v.GetValueKind() != JsonValueKind.String || !Security.Networks.TryParse(v.GetValue<string>(), out _))
                    errors.Add($"شرط «{field}»: «{ConditionEvaluator.Str(g)}» نشانی یا بازهٔ شبکهٔ معتبری نیست (مثل 10.20.0.5 یا 10.20.0.0/16).");
        }
    }
}

/// <summary>Values available to conditions besides the row: the person and the environment.</summary>
public sealed class ConditionContext
{
    public Guid UserId { get; init; }
    public string Username { get; init; } = "";
    public string? Title { get; init; }
    public string? EmployeeNo { get; init; }
    public Guid? ManagerId { get; init; }
    public Guid? OrgUnitId { get; init; }
    public Guid[] OrgUnitPath { get; init; } = [];
    public Guid[] Groups { get; init; } = [];
    public Guid[] Roles { get; init; } = [];
    public JsonObject Attributes { get; init; } = new();
    public DateTime NowUtc { get; init; } = DateTime.UtcNow;
    public string? Ip { get; init; }
    /// <summary>Path (root … unit) of every org unit, so "inMyUnitTree" on a single unit value sees sub-units the way
    /// the SQL form does (iam.org_units.path). Without it only the person's own unit matches.</summary>
    public IReadOnlyDictionary<Guid, Guid[]>? UnitPaths { get; init; }

    public JsonNode? Ref(string path)
    {
        if (path.StartsWith("user.attributes.", StringComparison.Ordinal))
            return Attributes.TryGetPropertyValue(path["user.attributes.".Length..], out var v) ? v?.DeepClone() : null;
        return path switch
        {
            "user.id" => JsonValue.Create(UserId.ToString()),
            "user.username" => JsonValue.Create(Username),
            "user.title" => Title is null ? null : JsonValue.Create(Title),
            "user.employeeNo" => EmployeeNo is null ? null : JsonValue.Create(EmployeeNo),
            "user.managerId" => ManagerId is { } m ? JsonValue.Create(m.ToString()) : null,
            "user.orgUnitId" => OrgUnitId is { } u ? JsonValue.Create(u.ToString()) : null,
            "user.orgUnitPath" => new JsonArray(OrgUnitPath.Select(g => (JsonNode?)JsonValue.Create(g.ToString())).ToArray()),
            "user.groups" => new JsonArray(Groups.Select(g => (JsonNode?)JsonValue.Create(g.ToString())).ToArray()),
            "user.roles" => new JsonArray(Roles.Select(g => (JsonNode?)JsonValue.Create(g.ToString())).ToArray()),
            "env.now" => JsonValue.Create(NowUtc.ToString("O")),
            "env.today" => JsonValue.Create(Jalali.ToTehran(NowUtc).Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            "env.hour" => JsonValue.Create(Jalali.ToTehran(NowUtc).Hour),
            "env.weekday" => JsonValue.Create(((int)Jalali.ToTehran(NowUtc).DayOfWeek + 1) % 7),
            "env.ip" => Ip is null ? null : JsonValue.Create(Ip),
            _ => null,
        };
    }
}

/// <summary>
/// A date a condition names: a Jalali day — the Tehran day from its midnight (<see cref="Start"/>) to the next
/// (<see cref="End"/>) — or an instant (no <see cref="End"/>).
/// </summary>
public readonly record struct ConditionDate(DateTime Start, DateTime? End)
{
    /// <summary>Where an instant lies: before the date (-1), within its day or on its instant (0), after it (1).</summary>
    public int Order(DateTime t) => t < Start ? -1 : End is { } end ? (t >= end ? 1 : 0) : (t > Start ? 1 : 0);
}

public static class ConditionEvaluator
{
    /// <summary>Evaluates against a row whose fields are read by <paramref name="field"/> (null row: env/user-only conditions).</summary>
    public static bool Evaluate(JsonNode? cond, Func<string, JsonNode?> field, ConditionContext ctx)
    {
        if (cond is null) return true;
        if (cond is not JsonObject o) return false;
        if (o["all"] is JsonArray all) return all.All(x => Evaluate(x, field, ctx));
        if (o["any"] is JsonArray any) return any.Count == 0 || any.Any(x => Evaluate(x, field, ctx));
        if (o.ContainsKey("not")) return !Evaluate(o["not"], field, ctx);

        var name = o["field"]?.GetValue<string>() ?? "";
        var op = o["op"]?.GetValue<string>() ?? "eq";
        var left = name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal) ? ctx.Ref(name) : field(name);
        var right = o["ref"] is JsonValue r ? ctx.Ref(r.GetValue<string>()) : o["value"];

        switch (op)
        {
            case "empty": return IsBlank(left);
            case "notEmpty": return !IsBlank(left);
            case "isMe": return Str(left) == ctx.UserId.ToString();
            case "inMyGroups": return left is not null && ctx.Groups.Any(g => g.ToString() == Str(left));
            case "inMyUnit": return ctx.OrgUnitId is { } u && Str(left) == u.ToString();
            case "inMyUnitTree":
            {
                // the row's unit path (array) contains the person's unit, or the row's unit is the person's unit or one
                // below it (its path in iam.org_units contains the person's unit, as the SQL form checks)
                if (ctx.OrgUnitId is not { } mine) return false;
                if (left is JsonArray path) return path.Any(x => Str(x) == mine.ToString());
                var unit = Str(left);
                return unit == mine.ToString()
                    || (Guid.TryParse(unit, out var g) && g.ToString() == unit && ctx.UnitPaths is { } paths && paths.TryGetValue(g, out var up) && up.Contains(mine));
            }
            // the row's value as date fields store it (StoredDate) — other text, numbers and arrays are no date — against a
            // number of days (no number: nothing)
            case "withinLastDays": return StoredDate(left) is { } d1 && Since(right, ctx) is { } s1 && d1 >= s1;
            case "olderThanDays": return StoredDate(left) is { } d2 && Since(right, ctx) is { } s2 && d2 < s2;
            case "in": return right is JsonArray ra && ra.Any(x => Equal(left, x));
            case "nin": return right is not JsonArray rn || !rn.Any(x => Equal(left, x));
            case "between":
                return right is JsonArray { Count: 2 } b && Orderable(left, b[0]) && Orderable(left, b[1]) && Compare(left, b[0]) >= 0 && Compare(left, b[1]) <= 0;
            case "contains": return Contains(left, right);
            case "ncontains": return !Contains(left, right);
            // an array or an object is no text: it starts and ends with nothing (SQL has no text of it that memory has)
            case "startsWith": return left is not (JsonArray or JsonObject) && Norm(left).StartsWith(Norm(right), StringComparison.Ordinal);
            case "endsWith": return left is not (JsonArray or JsonObject) && Norm(left).EndsWith(Norm(right), StringComparison.Ordinal);
            case "eq": return Equal(left, right);
            case "ne": return !Equal(left, right);
            // ordering needs one value on each side (Orderable): a missing or empty value, several values, an object, a stored
            // date against what is no date, a number against what is no number is neither smaller nor larger
            case "gt": return Orderable(left, right) && Compare(left, right) > 0;
            case "gte": return Orderable(left, right) && Compare(left, right) >= 0;
            case "lt": return Orderable(left, right) && Compare(left, right) < 0;
            case "lte": return Orderable(left, right) && Compare(left, right) <= 0;
            // a text holding an IP address in one of the networks given (no other value is an address)
            case "inCidr":
                return left is JsonValue lv && lv.GetValueKind() == JsonValueKind.String && Security.Networks.Address(lv.GetValue<string>()) is { } at
                    && Cidrs(right).Any(n => n.Contains(at));
            default: return false;
        }
    }

    /// <summary>The networks «inCidr» is given: a text, or each text of a list, that names one
    /// (<see cref="Security.Networks"/>); anything else names none.</summary>
    internal static System.Net.IPNetwork[] Cidrs(JsonNode? right)
    {
        var networks = new List<System.Net.IPNetwork>();
        foreach (var x in right is JsonArray list ? list.ToArray() : [right])
            if (x is JsonValue v && v.GetValueKind() == JsonValueKind.String && Security.Networks.TryParse(v.GetValue<string>(), out var n)) networks.Add(n);
        return [.. networks];
    }

    /// <summary>A missing value, JSON null, an empty array or object, or text of white space only (.NET's white space:
    /// ConditionSql's <c>NonBlank</c> and web/src/lib/conditions.ts list the same characters).</summary>
    public static bool IsBlank(JsonNode? n) => n switch
    {
        null => true,
        JsonArray a => a.Count == 0,
        JsonObject o => o.Count == 0,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetValue<string>()),
        JsonValue v when v.GetValueKind() == JsonValueKind.Null => true,
        _ => false,
    };

    public static string Str(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() == JsonValueKind.True => "true",
        JsonValue v when v.GetValueKind() == JsonValueKind.False => "false",
        JsonValue v => v.ToJsonString(),
        _ => n.ToJsonString(),
    };

    private static string Norm(JsonNode? n) => PersianText.Normalize(Str(n));

    /// <summary>A value as a decimal, leniently (callers outside the condition language: counts, formats, decision
    /// tables). Conditions read numbers with <see cref="Number"/>, exactly and by one grammar with SQL and the browser.</summary>
    public static decimal? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        switch (v.GetValueKind())
        {
            case JsonValueKind.Number:
                return decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            case JsonValueKind.String:
                var s = v.GetValue<string>();
                return decimal.TryParse(PersianText.ToLatinDigits(s).Replace(",", "").Replace("٬", "").Replace("٫", "."), NumberStyles.Number, CultureInfo.InvariantCulture, out var p) ? p : null;
            default:
                return null;
        }
    }

    private static readonly Regex NumberText = new(@"^[ \t\n\v\f\r]*([-+]?)([0-9]*)(?:\.([0-9]*))?[ \t\n\v\f\r]*\z", RegexOptions.CultureInvariant);

    /// <summary>
    /// A value as a number of the condition language, exactly (<see cref="ExactNumber"/>, as PostgreSQL's numeric holds it —
    /// no decimal's 28 digits): a JSON number, or text of one as people write it — Persian or Arabic digits, «٬» or ","
    /// between thousands, «٫» or "." before decimals, one leading sign, white space around it; no exponent and no other
    /// form ("1e3", "5-" are text). SQL reads text the same way (core.cond_number), web/src/lib/conditions.ts too (num).
    /// Null for anything else, and for a number numeric cannot hold.
    /// </summary>
    internal static ExactNumber? Number(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        switch (v.GetValueKind())
        {
            case JsonValueKind.Number: return ExactNumber.Parse(v.ToJsonString());
            case JsonValueKind.String:
                var m = NumberText.Match(PersianText.ToLatinDigits(v.GetValue<string>()).Replace(",", "").Replace("٬", "").Replace('٫', '.'));
                if (!m.Success || m.Groups[2].Length + m.Groups[3].Length == 0) return null;
                return ExactNumber.Parse((m.Groups[1].Value == "-" ? "-" : "") + m.Groups[2].Value + (m.Groups[3].Success ? "." + m.Groups[3].Value : ""));
            default: return null;
        }
    }

    private static readonly Regex JalaliPattern =
        new("^([0-9]{4})[/-]([0-9]{1,2})[/-]([0-9]{1,2})(?:[ T]([0-9]{1,2}):([0-9]{2})(?::([0-9]{2}))?)?$", RegexOptions.CultureInvariant);

    /// <summary>
    /// A date written the Jalali way — 1404/07/01, 1404-7-1, ۱۴۰۴/۰۷/۰۱ — as its day: the Tehran day from its midnight to the
    /// next, as RQL reads a day; with a Tehran time (1404/07/01 08:30, seconds optional) as that instant. Null when the text
    /// is no such date (the year must be 1200–1600 and the day one of the month's). web/src/lib/conditions.ts reads them alike.
    /// </summary>
    public static ConditionDate? JalaliDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = JalaliPattern.Match(PersianText.ToLatinDigits(text.Trim()));
        if (!m.Success) return null;
        int y = int.Parse(m.Groups[1].ValueSpan, CultureInfo.InvariantCulture), mo = int.Parse(m.Groups[2].ValueSpan, CultureInfo.InvariantCulture),
            d = int.Parse(m.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
        if (y is < 1200 or > 1600 || mo is < 1 or > 12 || d < 1 || d > Jalali.DaysInMonth(y, mo)) return null;
        if (m.Groups[4].Success)
        {
            int hh = int.Parse(m.Groups[4].ValueSpan, CultureInfo.InvariantCulture), mm = int.Parse(m.Groups[5].ValueSpan, CultureInfo.InvariantCulture),
                ss = m.Groups[6].Success ? int.Parse(m.Groups[6].ValueSpan, CultureInfo.InvariantCulture) : 0;
            if (hh > 23 || mm > 59 || ss > 59) return null;
            return new ConditionDate(Jalali.ToUtc(y, mo, d, hh, mm).AddSeconds(ss), null);
        }
        var start = Jalali.ToUtc(y, mo, d);
        // the next Tehran midnight: a day was 23 or 25 hours long where the clocks changed (before 1401)
        return new ConditionDate(start, Jalali.FromTehran(Jalali.ToTehran(start).Date.AddDays(1)));
    }

    /// <summary>
    /// Equality as <see cref="ConditionSql"/> and web/src/lib/conditions.ts see it: a missing or blank value equals only
    /// another one (SQL turns eq/ne with a blank side into empty/notEmpty); a JSON number equals a number or text of that
    /// number (<see cref="Number"/>) and nothing else; two texts are equal as normalised text, as a text column compares
    /// (09121234567 is not 9121234567, 1,500 not 1500).
    /// </summary>
    private static bool EqualsLoose(JsonNode? a, JsonNode? b)
    {
        if (IsBlank(a) || IsBlank(b)) return IsBlank(a) && IsBlank(b);
        if (IsNumber(a) || IsNumber(b))
            return a is JsonValue && b is JsonValue && !IsBoolean(a!) && !IsBoolean(b!) && Number(a) is { } x && Number(b) is { } y && x == y;
        return string.Equals(Norm(a), Norm(b), StringComparison.Ordinal);
    }

    /// <summary>
    /// Equality of eq, ne, in and nin — the one rule, which ConditionSql's own Equal compiles value by value and
    /// web/src/lib/conditions.ts's equal follows. A blank value equals a blank one only. An array (tags, a multi-select, a
    /// grid's rows) equals a value it holds (<see cref="Holds"/>): «یکی از [محرمانه]» on a multi-select holds for the records
    /// tagged so, «هیچ‌کدام از» for the others. An object equals the same row (<see cref="SameJson"/>), nothing else. A text
    /// that is the JSON of a non-empty array (<see cref="Several"/>) is no single value: it equals none. A stored date
    /// (<see cref="StoredDate"/>) equals a date literal on its instant or within its Jalali day and nothing else, as a date
    /// column in SQL; anything else as <see cref="EqualsLoose"/> has it.
    /// </summary>
    private static bool Equal(JsonNode? left, JsonNode? right)
    {
        if (IsBlank(right)) return IsBlank(left);
        if (left is JsonArray a) return Holds(a, right);
        if (left is JsonObject) return Row(left) is { } l && Row(right) is { } r && Storable(l) && Storable(r) && SameJson(l, r);
        if (Several(left)) return false;
        if (StoredDate(left) is { } t) return DateLiteral(right) is { } d && d.Order(t) == 0;
        return EqualsLoose(left, right);
    }

    /// <summary>Ordering (gt, gte, lt, lte, and each end of between) needs one value on each side: neither may be missing or
    /// blank, several values (<see cref="Several"/>: the row's, or the literal's or ref's) or an object; a stored date orders
    /// against a date literal only and a JSON number against a number only, as a date or number column in SQL. Then
    /// <see cref="Compare"/>.</summary>
    private static bool Orderable(JsonNode? left, JsonNode? right) =>
        !IsBlank(left) && !IsBlank(right) && !Several(left) && !Several(right) && left is not JsonObject
        && (StoredDate(left) is null || DateLiteral(right) is not null)
        && (!IsNumber(left) || Number(right) is not null);

    /// <summary>Several values: a non-empty array, or a text that is the JSON of one (<see cref="ArrayText"/>). ConditionSql
    /// asks it of literals.</summary>
    internal static bool Several(JsonNode? n) => n is JsonArray { Count: > 0 } || ArrayText(n) is { Count: > 0 };

    /// <summary>What contains asks: whether an array holds the value (<see cref="Holds"/>), a text that is the JSON of an
    /// array a row (<see cref="ArrayInText"/>), other text the value's text; an object holds nothing.</summary>
    private static bool Contains(JsonNode? left, JsonNode? right) => left switch
    {
        JsonArray a => Holds(a, right),
        JsonObject => false,
        _ => ArrayInText(left, right) is { } t ? Holds(t, right) : Norm(left).Contains(Norm(right), StringComparison.Ordinal),
    };

    /// <summary>
    /// Whether an array holds <paramref name="value"/>. A row — an object, or its JSON text — is held when an element is the
    /// same JSON value (<see cref="SameJson"/>): a grid's rows, which SQL reads as jsonb text ({"price": 1}) and automation's
    /// runs as compact JSON ({"price":1}), match whatever the order of their cells, the spacing or the form of their numbers
    /// (ConditionSql compares them as jsonb). A row jsonb cannot hold (<see cref="Storable"/>) is held by none and an element
    /// jsonb cannot hold holds none, as SQL can read neither. Other values are held by an element equal to them as
    /// <see cref="EqualsLoose"/> has it (a date in an array is the text it is); an element that is itself an array or an
    /// object holds no such value.
    /// </summary>
    private static bool Holds(JsonArray elements, JsonNode? value) =>
        Row(value) is { } row
            ? Storable(row) && elements.Any(x => Row(x) is { } r && Storable(r) && SameJson(r, row))
            : elements.Any(x => x is not (JsonArray or JsonObject) && EqualsLoose(x, value));

    /// <summary>
    /// The elements of a text that is the JSON of an array, as ConditionSql reads such a text (normalised, then as jsonb): a
    /// text field or a process variable holding such a text. Null for any other value, and for JSON jsonb cannot hold, which
    /// SQL reads as text.
    /// </summary>
    private static JsonArray? ArrayText(JsonNode? text)
    {
        // normalising never makes a '[': most texts are known not to be one without it
        if (text is not JsonValue v || v.GetValueKind() != JsonValueKind.String || !v.GetValue<string>().Contains('[')) return null;
        var normalized = PersianText.Normalize(v.GetValue<string>());
        if (!normalized.AsSpan().TrimStart(" \t\r\n").StartsWith("[")) return null;
        try { return JsonNode.Parse(normalized) is JsonArray a && Storable(a) ? a : null; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException) { return null; }
    }

    /// <summary>A text that is the JSON of an array holds a row (<paramref name="value"/>) as the array does
    /// (<see cref="ArrayText"/>); other values it holds as any text, by its words (null).</summary>
    private static JsonArray? ArrayInText(JsonNode? text, JsonNode? value) => Row(value) is null ? null : ArrayText(text);

    /// <summary>
    /// A grid's row as conditions compare it: a JSON object, given as one or as its JSON text, with its names and texts
    /// normalised (<see cref="PersianText.Normalize"/> — SQL normalises the text, reads it as jsonb, and normalises the names
    /// and texts that were escaped); null when the value is not one. An empty object is a row too. A name given twice keeps
    /// its last value, as in jsonb.
    /// </summary>
    public static JsonObject? Row(JsonNode? n)
    {
        string text;
        switch (n)
        {
            case JsonObject o: text = o.ToJsonString(); break;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String:
                text = PersianText.Normalize(v.GetValue<string>());
                if (!text.AsSpan().TrimStart(" \t\r\n").StartsWith("{")) return null;
                break;
            default: return null;
        }
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? (JsonObject?)NormalizedJson(doc.RootElement) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { return null; } // not JSON, or text that is no valid UTF-16
    }

    private static JsonNode? NormalizedJson(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in e.EnumerateObject()) o[PersianText.Normalize(p.Name)] = NormalizedJson(p.Value);
                return o;
            case JsonValueKind.Array: return new JsonArray(e.EnumerateArray().Select(NormalizedJson).ToArray());
            case JsonValueKind.String: return JsonValue.Create(PersianText.Normalize(e.GetString()));
            case JsonValueKind.Number: return JsonValue.Create(e.Clone());
            case JsonValueKind.True: return JsonValue.Create(true);
            case JsonValueKind.False: return JsonValue.Create(false);
            default: return null;
        }
    }

    /// <summary>Equality of normalised JSON values as jsonb has it: objects with the same names and equal values, arrays
    /// element by element, numbers by their exact value (1.0 is 1; <see cref="ExactNumber"/>), texts, booleans and null as
    /// they are — no text equals a number.</summary>
    private static bool SameJson(JsonNode? a, JsonNode? b)
    {
        switch (a, b)
        {
            case (null, null): return true;
            case (JsonObject x, JsonObject y):
                return x.Count == y.Count && x.All(p => y.TryGetPropertyValue(p.Key, out var other) && SameJson(p.Value, other));
            case (JsonArray x, JsonArray y):
                return x.Count == y.Count && x.Zip(y).All(t => SameJson(t.First, t.Second));
            case (JsonValue x, JsonValue y):
                var kind = x.GetValueKind();
                if (kind != y.GetValueKind()) return false;
                return kind switch
                {
                    JsonValueKind.String => x.GetValue<string>() == y.GetValue<string>(),
                    JsonValueKind.Number => ExactNumber.Parse(x.ToJsonString()) is { } p && ExactNumber.Parse(y.ToJsonString()) is { } q && p == q,
                    _ => true,
                };
            default: return false;
        }
    }

    /// <summary>Whether PostgreSQL's jsonb can hold the value: no U+0000 in a name or a text, and every number within the
    /// range of numeric (<see cref="ExactNumber"/>).</summary>
    public static bool Storable(JsonNode? n) => n switch
    {
        JsonObject o => o.All(p => !p.Key.Contains('\0') && Storable(p.Value)),
        JsonArray a => a.All(Storable),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => !v.GetValue<string>().Contains('\0'),
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => ExactNumber.Parse(v.ToJsonString()) is not null,
        _ => true,
    };

    /// <summary>
    /// A number as PostgreSQL's numeric holds it, which is how SQL and jsonb compare numbers: exactly, by its sign, its
    /// significant digits and the place of the first one (1.0 is 1 and -0 is 0; 1e400 is not 2e400, nor is a 32-digit
    /// reference the one after it). <see cref="Parse"/> gives null for a number numeric cannot hold: more than 131072
    /// digits before the point, more than 16383 after it as written, or an exponent beyond ±1073741823 (numeric_in).
    /// </summary>
    internal readonly record struct ExactNumber(bool Negative, string Digits, long Place) : IComparable<ExactNumber>
    {
        public static ExactNumber? Parse(string s)
        {
            var i = 0;
            var negative = s.StartsWith('-');
            if (negative) i++;
            var start = i;
            while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
            var whole = s[start..i];
            var fraction = "";
            if (i < s.Length && s[i] == '.')
            {
                var from = ++i;
                while (i < s.Length && char.IsAsciiDigit(s[i])) i++;
                fraction = s[from..i];
            }
            long exponent = 0;
            if (i < s.Length && s[i] is 'e' or 'E')
            {
                var below = ++i < s.Length && s[i] == '-';
                if (i < s.Length && s[i] is '-' or '+') i++;
                if (i == s.Length) return null;
                for (; i < s.Length; i++)
                {
                    if (!char.IsAsciiDigit(s[i])) return null;
                    exponent = exponent * 10 + (s[i] - '0');
                    if (exponent > int.MaxValue / 2) return null;
                }
                if (below) exponent = -exponent;
            }
            if (i != s.Length || whole.Length + fraction.Length == 0) return null;
            if (Math.Max(0, fraction.Length - exponent) > 16383) return null;
            var digits = whole + fraction;
            var first = digits.AsSpan().IndexOfAnyExcept('0');
            if (first < 0) return new ExactNumber(false, "", 0);
            var place = whole.Length - 1 - first + exponent;
            return place >= 131072 ? null : new ExactNumber(negative, digits[first..].TrimEnd('0'), place);
        }

        private int Sign => Digits.Length == 0 ? 0 : Negative ? -1 : 1;

        public int CompareTo(ExactNumber other)
        {
            if (Sign != other.Sign) return Sign.CompareTo(other.Sign);
            if (Sign == 0) return 0;
            if (Place != other.Place) return Place > other.Place ? Sign : -Sign;
            var width = Math.Max(Digits.Length, other.Digits.Length);
            return Math.Sign(string.CompareOrdinal(Digits.PadRight(width, '0'), other.Digits.PadRight(width, '0'))) * Sign;
        }

        /// <summary>numeric's text of the number (0.15E4 is 1500), exactly, for an SQL parameter.</summary>
        public string ToSql() => Digits.Length == 0 ? "0" : $"{(Negative ? "-" : "")}0.{Digits}E{Place + 1}";

        public double ToDouble() => double.Parse(ToSql(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    internal static bool IsBoolean(JsonNode n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static readonly Regex StoredPattern = new(
        @"^([0-9]{4})-([0-9]{2})-([0-9]{2})(?:[T ]([0-9]{2}):([0-9]{2})(?::([0-9]{2})(?:\.([0-9]+))?)?(Z|[-+][0-9]{2}(?::?[0-9]{2})?)?)?\z",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// A value as date fields store it — an ISO date or instant of the Gregorian calendar: 2025-10-07, 2025-10-07T10:00,
    /// 2025-10-07 10:00:00.1234567Z, …+03:30, …+0330, …+03 — as its instant: a real day of its month, hours 00–23, minutes and
    /// seconds 00–59, an offset up to 14:59, fractions of a second cut to microseconds (as PostgreSQL keeps them); a date or
    /// time without an offset is Tehran's wall clock (<see cref="TehranClock.FromTehran"/>: a date alone is its Tehran
    /// midnight, the start of the Jalali day it is — 2025-09-23 and 2025-09-23T00:00 are one instant, as everywhere text is
    /// read: <see cref="TehranClock.TryParseInstant"/>). A year of 1200–1600 is the Jalali calendar's, never a stored date.
    /// Null for anything else — other text (2025/10/07, 10/7/2025, "Oct 7, 2025"), a number, an array. ConditionSql reads
    /// text the same way (core.cond_date), web/src/lib/conditions.ts too (storedDate).
    /// </summary>
    public static DateTime? StoredDate(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? StoredDate(v.GetValue<string>()) : null;

    private static DateTime? StoredDate(string s)
    {
        var m = StoredPattern.Match(s);
        if (!m.Success) return null;
        int Part(int g) => int.Parse(m.Groups[g].ValueSpan, CultureInfo.InvariantCulture);
        int y = Part(1), mo = Part(2), d = Part(3);
        if (y == 0 || y is >= 1200 and <= 1600 || mo is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo)) return null;
        int hh = 0, mi = 0, ss = 0, us = 0;
        int? offset = null;
        if (m.Groups[4].Success)
        {
            hh = Part(4); mi = Part(5); ss = m.Groups[6].Success ? Part(6) : 0;
            if (hh > 23 || mi > 59 || ss > 59) return null;
            if (m.Groups[7].Success) us = int.Parse(m.Groups[7].Value.PadRight(6, '0')[..6], CultureInfo.InvariantCulture);
            if (m.Groups[8].Value == "Z") offset = 0;
            else if (m.Groups[8].Success)
            {
                var z = m.Groups[8].Value;
                int oh = int.Parse(z.AsSpan(1, 2), CultureInfo.InvariantCulture), om = z.Length > 3 ? int.Parse(z.Replace(":", "").AsSpan(3), CultureInfo.InvariantCulture) : 0;
                if (oh > 14 || om > 59) return null;
                offset = (z[0] == '-' ? -1 : 1) * (oh * 60 + om);
            }
        }
        var local = new DateTime(y, mo, d, hh, mi, ss).AddTicks(us * 10L);
        // without an offset Tehran's wall clock, its range kept here (FromTehran would clamp it to DateTime's)
        var ticks = local.Ticks - (offset ?? TehranClock.WallOffsetMinutes(local)) * TimeSpan.TicksPerMinute;
        return ticks is < 0 || ticks > DateTime.MaxValue.Ticks ? null : new DateTime(ticks, DateTimeKind.Utc);
    }

    /// <summary>A literal (or a ref's value) as a date: a Jalali day or time (<see cref="JalaliDate"/>), or an ISO date or
    /// instant as <see cref="StoredDate"/> reads it (a date alone is its Tehran midnight, as date fields read it), its digits
    /// Persian or Latin; null when it is no date.</summary>
    public static ConditionDate? DateLiteral(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        var s = v.GetValue<string>();
        if (JalaliDate(s) is { } j) return j;
        return StoredDate(PersianText.ToLatinDigits(s).Trim()) is { } t ? new ConditionDate(t, null) : null;
    }

    private static readonly Regex StoredNormalized = new(
        @"^[0-9]{4}-[0-9]{2}-[0-9]{2}(?:[t ][0-9]{2}:[0-9]{2}(?::[0-9]{2}(?:\.[0-9]+)?)?(?:z|[-+][0-9]{2}(?::?[0-9]{2})?)?)?\z", RegexOptions.CultureInvariant);

    /// <summary>Whether a literal that is no date could still be equal as text, once normalised, to a stored date (a
    /// lower-case "t" or "z", a ZWNJ for the space): a stored date equals no such literal, so ConditionSql cannot compare
    /// it with a text column plainly.</summary>
    internal static bool MayEqualAStoredDate(JsonNode? v) =>
        v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String && StoredNormalized.IsMatch(Norm(v));

    /// <summary>
    /// A stored date (the row's value) against a date literal, as instants: before (-1), within the literal's Jalali day or on
    /// its instant (0), after it (1) — so «&lt;= ۱۴۰۴/۰۷/۰۱» holds all through that Tehran day, for an instant and for the date
    /// 2025-09-23 alike. Null when the two are not a stored date and a date.
    /// </summary>
    private static int? DateOrder(JsonNode? value, JsonNode? literal) =>
        StoredDate(value) is { } t && DateLiteral(literal) is { } d ? d.Order(t) : null;

    /// <summary>Ordering of the row's value against a literal, once <see cref="Orderable"/>: numbers (or text of numbers) as
    /// numbers, exactly, a stored date against a date literal as instants (<see cref="DateOrder"/>), other text by code points
    /// — as a text column orders in SQL and as web/src/lib/conditions.ts does (1404/7/5 in a text field is text).</summary>
    private static int Compare(JsonNode? a, JsonNode? b)
    {
        if (Number(a) is { } x && Number(b) is { } y) return x.CompareTo(y);
        if (DateOrder(a, b) is { } c) return c;
        return string.CompareOrdinal(Norm(a), Norm(b));
    }

    /// <summary>The instant a number of days (withinLastDays, olderThanDays) reaches back to from now; null when the value
    /// is no number (<see cref="Number"/>). Beyond the calendar it is its first or last instant: every date, or none.</summary>
    public static DateTime? Since(JsonNode? days, ConditionContext ctx)
    {
        if (Number(days) is not { } n) return null;
        var d = n.ToDouble();
        if (d >= (ctx.NowUtc - DateTime.MinValue).TotalDays - 1) return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
        if (-d >= (DateTime.MaxValue - ctx.NowUtc).TotalDays - 1) return DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
        return ctx.NowUtc.AddDays(-d);
    }

    /// <summary>A literal as a unit's, a person's or an item's id, as a uuid column compares it: the text of one in its
    /// usual form (36 characters with hyphens, either case) and nothing else — the evaluator compares such ids as text.</summary>
    internal static Guid? Uuid(JsonNode? v)
    {
        if (v is not JsonValue jv || jv.GetValueKind() != JsonValueKind.String) return null;
        var s = Norm(v);
        return Guid.TryParseExact(s, "D", out var g) && g.ToString("D") == s ? g : null;
    }
}

/// <summary>Kinds of a field as SQL sees it (decides casts and comparisons). Json is a jsonb value (a process's
/// variable): each JSON type compares as the evaluator reads that value.</summary>
public enum FieldKind { Text, Number, Date, Bool, Uuid, TextArray, UuidArray, Json }

/// <summary>
/// Compiles a condition to a SQL boolean expression with Dapper parameters, for WHERE/FILTER/CASE contexts.
/// Comparisons are emitted plainly (so PostgreSQL can use indexes on large tables); a comparison with NULL
/// yields NULL, which WHERE treats as false, and every negation is written "(x) is not true", so the result
/// agrees with <see cref="ConditionEvaluator"/> (tests/Core/ConditionTests.cs). Do not SELECT it as a value.
/// </summary>
public sealed class ConditionSql
{
    /// <summary>A regular expression a text that is not blank matches: a character other than white space — the evaluator's
    /// IsBlank (.NET's white space; web/src/lib/conditions.ts lists the same). PostgreSQL's [:space:] depends on the locale
    /// (it missed a no-break space).</summary>
    private const string NonBlank = @"'[^\t\n\v\f\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]'";

    private readonly Func<string, (string Sql, FieldKind Kind)?> _resolve;
    private readonly ConditionContext _ctx;
    private readonly DynamicParameters _args;
    private readonly string _prefix;
    private int _n;

    /// <param name="resolve">maps a field name to a SQL expression and its kind (null = unknown field: the condition is false)</param>
    public ConditionSql(Func<string, (string Sql, FieldKind Kind)?> resolve, ConditionContext ctx, DynamicParameters args, string paramPrefix = "c")
    {
        _resolve = resolve; _ctx = ctx; _args = args; _prefix = paramPrefix;
    }

    public string Compile(JsonNode? cond)
    {
        if (cond is null) return "true";
        if (cond is not JsonObject o) return "false";
        if (o["all"] is JsonArray all) return all.Count == 0 ? "true" : "(" + string.Join(" and ", all.Select(Compile)) + ")";
        if (o["any"] is JsonArray any) return any.Count == 0 ? "true" : "(" + string.Join(" or ", any.Select(Compile)) + ")";
        if (o.ContainsKey("not")) return "((" + Compile(o["not"]) + ") is not true)";

        var name = o["field"]?.GetValue<string>() ?? "";
        var op = o["op"]?.GetValue<string>() ?? "eq";
        JsonNode? right = o["ref"] is JsonValue r ? _ctx.Ref(r.GetValue<string>()) : o["value"];

        if (name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal))
        {
            // no row column involved: decide now
            var bound = ConditionEvaluator.Evaluate(o, _ => null, _ctx);
            return bound ? "true" : "false";
        }
        if (_resolve(name) is not { } f) return "false";
        var (col, kind) = f;
        // a yes/no column compares as its text, "true" or "false", as the evaluator reads JSON true and false (Str): «بله»
        // or 1 is not true there either, and lists of values compile as for text
        if (kind == FieldKind.Bool) (col, kind) = ($"({col})::text", FieldKind.Text);
        return kind == FieldKind.Json ? JsonLeaf(op, right, col) : Leaf(op, right, col, kind);
    }

    private string P(object? v) { var p = $"{_prefix}{_n++}"; _args.Add(p, v); return "@" + p; }

    /// <summary>An exact number as a parameter: numeric's own text, so no digit is lost whatever its size.</summary>
    private string Num(ConditionEvaluator.ExactNumber n) => P(n.ToSql()) + "::numeric";

    private static bool IsJsonNumber(JsonNode? v) => v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number;

    /// <summary>Whether a row (ConditionEvaluator.Row) is among <paramref name="rows"/> (a query of jsonb rows); a row jsonb
    /// cannot hold (ConditionEvaluator.Storable) is among none.</summary>
    private string Held(JsonObject row, string rows) =>
        ConditionEvaluator.Storable(row) ? $"{P(row.ToJsonString())}::jsonb = any({rows})" : "false";

    /// <summary>One leaf on a column of the given kind (a yes/no column already read as text).</summary>
    private string Leaf(string op, JsonNode? right, string col, FieldKind kind)
    {
        string Typed(JsonNode? v) => kind switch
        {
            FieldKind.Number => ConditionEvaluator.Number(v) is { } n ? Num(n) : "null::numeric",
            FieldKind.Uuid => P(ConditionEvaluator.Uuid(v)) + "::uuid",
            _ => "core.fa_normalize(" + P(ConditionEvaluator.Str(v)) + ")",
        };
        var lhs = kind is FieldKind.Text ? $"core.fa_normalize({col})" : col;
        // an array column (tags, a multi-select, a grid's rows) holds values: eq and in ask whether it holds one (Holds),
        // ordering and the date and text operators never hold for it, as ConditionEvaluator has it
        var isArray = kind is FieldKind.TextArray or FieldKind.UuidArray;
        string Empty() => kind switch
        {
            FieldKind.Text => $"(coalesce({col}::text ~ {NonBlank}, false) is not true)",
            FieldKind.TextArray or FieldKind.UuidArray => $"(coalesce(cardinality({col}), 0) = 0)",
            _ => $"({col} is null)",
        };
        // a text that is the JSON of a non-empty array (ConditionEvaluator.Several) is no single value: text comparisons
        // leave it out — those with a value that could be such a text (eq, in) and every ordering
        string NotSeveral()
        {
            var t = $"core.fa_normalize({col}::text)";
            return $"(case when ltrim({t}, ' ' || chr(9) || chr(10) || chr(13)) like '[%' and pg_input_is_valid({t}, 'jsonb') " +
                   $"then (case when jsonb_typeof({t}::jsonb) = 'array' then jsonb_array_length({t}::jsonb) = 0 else true end) else true end)";
        }
        static bool LikeArray(JsonNode? v) => PersianText.Normalize(ConditionEvaluator.Str(v)).AsSpan().TrimStart(" \t\r\n").StartsWith("[");
        // a date literal (ConditionEvaluator.DateLiteral) against an instant: a Jalali day is its Tehran day, from its midnight
        // to the next ("> day" is from the next midnight on, "<= day" up to it, "= day" within it), as the evaluator's DateOrder
        string Dated(string ts, string cmp, ConditionDate d)
        {
            var at = P(d.Start) + "::timestamptz";
            if (d.End is not { } end) return $"({ts} {cmp} {at})";
            var next = P(end) + "::timestamptz";
            return cmp switch
            {
                ">" => $"({ts} >= {next})",
                ">=" => $"({ts} >= {at})",
                "<" => $"({ts} < {at})",
                "<=" => $"({ts} < {next})",
                _ => $"({ts} >= {at} and {ts} < {next})",
            };
        }
        // text holding a stored date (ConditionEvaluator.StoredDate) as that instant, null for other text: a stored date
        // compares with a date literal as instants and with nothing else (the JSON text of an array is never one)
        var stored = $"core.cond_date({col}::text)";
        // ordering as the evaluator does it (ConditionEvaluator.Orderable, then Compare): a blank value on either side, an
        // array column or a text that is the JSON of a non-empty array never compares, nor does a literal that is several
        // values; a date column, or a stored date, only against a date literal; then text holding numbers compares as
        // numbers, other text by code points (collate "C" is the evaluator's ordinal order, whatever the database's collation)
        string Ordered(string cmp, JsonNode? v)
        {
            if (ConditionEvaluator.IsBlank(v) || ConditionEvaluator.Several(v) || isArray) return "false";
            var date = ConditionEvaluator.DateLiteral(v);
            if (kind == FieldKind.Date) return date is { } at ? Dated(col, cmp, at) : "false";
            if (kind != FieldKind.Text) return $"({lhs} {cmp} {Typed(v)})";
            var present = $"(coalesce({col}::text ~ {NonBlank}, false) and {NotSeveral()})";
            var text = $"(core.fa_normalize({col}) collate \"C\" {cmp} core.fa_normalize({P(ConditionEvaluator.Str(v))}) collate \"C\")";
            if (date is { } d) return $"({present} and case when {stored} is not null then {Dated(stored, cmp, d)} else {text} end)";
            if (ConditionEvaluator.Number(v) is { } n)
                return $"({present} and {stored} is null and case when core.cond_number({col}::text) is not null then core.cond_number({col}::text) {cmp} {Num(n)} else {text} end)";
            return $"({present} and {stored} is null and {text})";
        }
        // whether an array column holds the value, as the evaluator's Holds: a row as jsonb among the elements that are JSON
        // rows, a blank value a blank element, a JSON number an element holding that number, another value an element of the
        // same normalised text (an id column: the same id)
        string Holds(JsonNode? v)
        {
            var row = ConditionEvaluator.Row(v);
            if (kind == FieldKind.UuidArray)
            {
                if (row is not null || IsJsonNumber(v)) return "false";
                if (ConditionEvaluator.IsBlank(v)) return $"exists (select 1 from unnest({col}) x where x is null)";
                return ConditionEvaluator.Uuid(v) is { } g ? $"{P(g)}::uuid = any({col})" : "false";
            }
            if (row is not null) return Held(row, $"select {RowOfText("x")} from unnest({col}) x");
            if (ConditionEvaluator.IsBlank(v)) return $"exists (select 1 from unnest({col}) x where coalesce(x ~ {NonBlank}, false) is not true)";
            if (IsJsonNumber(v))
                return ConditionEvaluator.Number(v) is { } n ? $"exists (select 1 from unnest({col}) x where core.cond_number(x) = {Num(n)})" : "false";
            return $"core.fa_normalize({P(ConditionEvaluator.Str(v))}) = any(select core.fa_normalize(x) from unnest({col}) x)";
        }
        // values eq/ne/in/nin compare by a rule of their own on a text column (Equal below): a date literal, a JSON number,
        // and a text a stored date could be equal to once normalised (which no stored date equals)
        bool Special(JsonNode? v) =>
            kind == FieldKind.Text && !ConditionEvaluator.IsBlank(v)
            && (ConditionEvaluator.DateLiteral(v) is not null || IsJsonNumber(v) || ConditionEvaluator.MayEqualAStoredDate(v));
        // equality of eq/ne/in/nin as the evaluator's Equal, one value at a time: a blank value is IS EMPTY (an empty array
        // too); an array column holds the value or not; a date column, and text holding a stored date, equal a date literal
        // within its day or on its instant and nothing else; a JSON number equals text holding that number and nothing else;
        // a value that could be the JSON text of an array leaves such texts out (NotSeveral)
        string Equal(JsonNode? v)
        {
            if (ConditionEvaluator.IsBlank(v)) return Empty();
            if (isArray) return Holds(v);
            var d = ConditionEvaluator.DateLiteral(v);
            if (kind == FieldKind.Date) return d is { } date ? Dated(col, "=", date) : "false";
            if (kind != FieldKind.Text) return $"({lhs} = {Typed(v)})";
            if (d is { } dt) return $"(case when {stored} is not null then {Dated(stored, "=", dt)} else {lhs} = {Typed(v)} end)";
            if (IsJsonNumber(v)) return ConditionEvaluator.Number(v) is { } n ? $"(core.cond_number({col}::text) = {Num(n)})" : "false";
            if (ConditionEvaluator.MayEqualAStoredDate(v)) return $"({stored} is null and {lhs} = {Typed(v)})";
            if (LikeArray(v)) return $"(({lhs} = {Typed(v)}) and {NotSeveral()})";
            return $"({lhs} = {Typed(v)})";
        }

        switch (op)
        {
            // text of white space only is empty, as the evaluator's IsBlank reads it
            case "empty": return Empty();
            case "notEmpty": return $"({Empty()} is not true)";
            case "isMe": return $"{col}::text = {P(_ctx.UserId.ToString())}";
            case "inMyGroups": return $"{col}::text = any({P(_ctx.Groups.Select(g => g.ToString()).ToArray())})";
            case "inMyUnit": return _ctx.OrgUnitId is { } u ? $"{col}::text = {P(u.ToString())}" : "false";
            case "inMyUnitTree":
                if (_ctx.OrgUnitId is not { } tu) return "false";
                return kind switch
                {
                    FieldKind.UuidArray => $"{P(tu)}::uuid = any({col})",
                    FieldKind.TextArray => $"{P(tu.ToString())} = any({col})",
                    _ => $"exists (select 1 from iam.org_units ou where ou.id::text = {col}::text and {P(tu)}::uuid = any(ou.path))",
                };
            case "withinLastDays":
            case "olderThanDays":
            {
                // a date column, or text holding a stored date (as the evaluator's StoredDate); a number of days or nothing
                if (ConditionEvaluator.Since(right, _ctx) is not { } since) return "false";
                var cmp = op == "withinLastDays" ? ">=" : "<";
                return kind switch
                {
                    FieldKind.Date => $"({col} {cmp} {P(since)}::timestamptz)",
                    FieldKind.Text => $"({stored} {cmp} {P(since)}::timestamptz)",
                    _ => "false",
                };
            }
            case "in":
            case "nin":
            {
                var items = right as JsonArray ?? [];
                string expr;
                if (items.Count == 0) expr = "false";
                // each value as eq compares it: on an array column (holds), a date column, with a blank value (IS EMPTY — a
                // missing value or text of spaces, which the list below would not find) or a value with a rule of its own
                else if (isArray || kind == FieldKind.Date || items.Any(ConditionEvaluator.IsBlank) || items.Any(Special))
                    expr = "(" + string.Join(" or ", items.Select(Equal)) + ")";
                else
                {
                    string list = kind switch
                    {
                        FieldKind.Number => P(items.Select(ConditionEvaluator.Number).Where(x => x is not null).Select(x => x!.Value.ToSql()).ToArray()) + "::numeric[]",
                        FieldKind.Uuid => P(items.Select(ConditionEvaluator.Uuid).Where(x => x is not null).Select(x => x!.Value).ToArray()) + "::uuid[]",
                        _ => P(items.Select(x => PersianText.Normalize(ConditionEvaluator.Str(x))).ToArray()) + "::text[]",
                    };
                    expr = $"{lhs} = any({list})";
                    if (kind == FieldKind.Text && items.Any(LikeArray)) expr = $"({expr}) and {NotSeveral()}";
                }
                return op == "in" ? $"({expr})" : $"(({expr}) is not true)";
            }
            case "between":
            {
                if (right is not JsonArray { Count: 2 } b || isArray || b.Any(x => ConditionEvaluator.IsBlank(x) || ConditionEvaluator.Several(x))) return "false";
                return kind is FieldKind.Text or FieldKind.Date ? $"({Ordered(">=", b[0])} and {Ordered("<=", b[1])})" : $"({lhs} between {Typed(b[0])} and {Typed(b[1])})";
            }
            case "contains":
            case "ncontains":
            {
                // a row (an object, or its JSON text — a grid's row) is compared as jsonb with the elements that are JSON,
                // normalised as the evaluator normalises them (ConditionEvaluator.Row), so the order of the cells, the spacing
                // and the form of numbers do not matter; elements that are no JSON hold no row, and a row jsonb cannot hold
                // (ConditionEvaluator.Storable) is held by none
                var row = ConditionEvaluator.Row(right);
                string expr = kind switch
                {
                    FieldKind.TextArray or FieldKind.UuidArray => Holds(right),
                    // a text that is the JSON of an array holds rows as the array does (ConditionEvaluator.ArrayInText);
                    // other text holds the row's text, as any text
                    FieldKind.Text when row is not null =>
                        $"(select case when jsonb_typeof(j.v) = 'array' then {Held(row, $"select {RowOfElement("e")} from jsonb_array_elements(j.v) e")} " +
                        $"else strpos(j.t, core.fa_normalize({P(ConditionEvaluator.Str(right))})) > 0 end " +
                        $"from (select n.t, case when pg_input_is_valid(n.t, 'jsonb') then n.t::jsonb end as v from (select core.fa_normalize({col}::text) as t) n) j)",
                    _ => $"strpos(core.fa_normalize({col}::text), core.fa_normalize({P(ConditionEvaluator.Str(right))})) > 0",
                };
                return op == "contains" ? $"({expr})" : $"(({expr}) is not true)";
            }
            // an array is no text (the evaluator has no text of it SQL has)
            case "startsWith":
                return isArray ? "false" : $"starts_with(core.fa_normalize({col}::text), core.fa_normalize({P(ConditionEvaluator.Str(right))}))";
            case "endsWith":
                return isArray ? "false" : $"(right(core.fa_normalize({col}::text), length(core.fa_normalize({P(ConditionEvaluator.Str(right))}))) = core.fa_normalize({P(ConditionEvaluator.Str(right))}))";
            case "eq":
                return Equal(right);
            // the negation of eq, as the evaluator's !Equal: a missing value differs from every value — also from one the
            // column's type cannot read (text that is no date on a date column), which "is distinct from" would find equal
            // to a missing value
            case "ne":
                return $"(({Equal(right)}) is not true)";
            case "gt": return Ordered(">", right);
            case "gte": return Ordered(">=", right);
            case "lt": return Ordered("<", right);
            case "lte": return Ordered("<=", right);
            // text holding an IP address (core.cond_inet reads it as Security.Networks does) in one of the networks given;
            // a column of another kind holds no address
            case "inCidr":
            {
                var networks = ConditionEvaluator.Cidrs(right);
                if (kind != FieldKind.Text || networks.Length == 0) return "false";
                return $"coalesce(core.cond_inet({col}::text) <<= any({P(networks.Select(n => n.ToString()).ToArray())}::cidr[]), false)";
            }
            default: return "false";
        }
    }

    /// <summary>
    /// One leaf on a jsonb value (a process's variable: <see cref="FieldKind.Json"/>), each JSON type as the evaluator reads
    /// that value: a text as a text column, a number as a number column, true and false as their text, an array as an array
    /// whose elements keep their types (<see cref="JsonArrayLeaf"/>), an object as a row (<see cref="JsonObjectLeaf"/>), a
    /// missing value or JSON null as a missing value. A case list in SQL and one case in memory then read a variable alike.
    /// </summary>
    private string JsonLeaf(string op, JsonNode? right, string j)
    {
        // a missing value and JSON null read as SQL null here too; not a constant null, which the planner would fold into
        // the branch (a cast of a constant in it, guarded by pg_input_is_valid, would then fail while planning)
        var scalar = $"({j} #>> '{{}}')";
        return $"(case jsonb_typeof({j}) when 'string' then {Leaf(op, right, scalar, FieldKind.Text)} " +
               $"when 'boolean' then {Leaf(op, right, scalar, FieldKind.Text)} " +
               $"when 'number' then {Leaf(op, right, $"{scalar}::numeric", FieldKind.Number)} " +
               $"when 'array' then {JsonArrayLeaf(op, right, j)} " +
               $"when 'object' then {JsonObjectLeaf(op, right, j)} " +
               $"else {Leaf(op, right, scalar, FieldKind.Text)} end)";
    }

    /// <summary>A jsonb array: empty when it has no element; eq, in and contains ask whether it holds the value
    /// (<see cref="JsonHolds"/>), ne, nin and ncontains whether it holds none; it is my unit tree when it holds my unit;
    /// ordering, the text and date operators and the person's operators never hold for it.</summary>
    private string JsonArrayLeaf(string op, JsonNode? right, string j)
    {
        string Equal(JsonNode? v) => ConditionEvaluator.IsBlank(v) ? $"(jsonb_array_length({j}) = 0)" : JsonHolds(j, v);
        string Any(JsonNode? list) => list is JsonArray { Count: > 0 } items ? "(" + string.Join(" or ", items.Select(Equal)) + ")" : "false";
        switch (op)
        {
            case "empty": return $"(jsonb_array_length({j}) = 0)";
            case "notEmpty": return $"(jsonb_array_length({j}) > 0)";
            case "eq": return Equal(right);
            case "ne": return $"(({Equal(right)}) is not true)";
            case "in": return Any(right);
            case "nin": return $"(({Any(right)}) is not true)";
            case "contains": return $"({JsonHolds(j, right)})";
            case "ncontains": return $"(({JsonHolds(j, right)}) is not true)";
            case "inMyUnitTree":
                return _ctx.OrgUnitId is { } u ? $"exists (select 1 from jsonb_array_elements({j}) e where (e #>> '{{}}') = {P(u.ToString())})" : "false";
            default: return "false";
        }
    }

    /// <summary>Whether a jsonb array holds a value, as the evaluator's Holds: a row as jsonb among its elements that are
    /// rows (or their JSON text); a blank value a JSON null or a text of white space; a JSON number an element that is that
    /// number or text of it; another value a text or true/false element of the same normalised text, or a number element
    /// when the value is text of that number. An element that is an array or an object holds no such value.</summary>
    private string JsonHolds(string j, JsonNode? v)
    {
        if (ConditionEvaluator.Row(v) is { } row) return Held(row, $"select {RowOfElement("e")} from jsonb_array_elements({j}) e");
        string Any(string test) => $"exists (select 1 from jsonb_array_elements({j}) e where {test})";
        const string text = "(e #>> '{}')";
        if (ConditionEvaluator.IsBlank(v))
            return Any($"(jsonb_typeof(e) = 'null' or (jsonb_typeof(e) = 'string' and coalesce({text} ~ {NonBlank}, false) is not true))");
        if (IsJsonNumber(v))
            return ConditionEvaluator.Number(v) is { } n
                ? Any($"(case jsonb_typeof(e) when 'number' then {text}::numeric = {Num(n)} when 'string' then core.cond_number({text}) = {Num(n)} else false end)")
                : "false";
        var s = P(PersianText.Normalize(ConditionEvaluator.Str(v)));
        var number = ConditionEvaluator.IsBoolean(v!) ? null : ConditionEvaluator.Number(v);
        return Any($"(case jsonb_typeof(e) when 'string' then core.fa_normalize({text}) = {s} when 'boolean' then {text} = {s} " +
                   $"when 'number' then {(number is { } x ? $"{text}::numeric = {Num(x)}" : "false")} else false end)");
    }

    /// <summary>A jsonb object: a row, empty when it has no name; eq and in ask for the same row (ConditionEvaluator.Row and
    /// SameJson: names and texts normalised, numbers by value), ne and nin for another; it holds, starts and ends with
    /// nothing, orders against nothing and is no date, no person and no unit.</summary>
    private string JsonObjectLeaf(string op, JsonNode? right, string j)
    {
        string Equal(JsonNode? v)
        {
            if (ConditionEvaluator.IsBlank(v)) return $"({j} = '{{}}'::jsonb)";
            return ConditionEvaluator.Row(v) is { } r && ConditionEvaluator.Storable(r) ? $"(core.fa_normalize({j}::text)::jsonb = {P(r.ToJsonString())}::jsonb)" : "false";
        }
        string Any(JsonNode? list) => list is JsonArray { Count: > 0 } items ? "(" + string.Join(" or ", items.Select(Equal)) + ")" : "false";
        return op switch
        {
            "empty" => $"({j} = '{{}}'::jsonb)",
            "notEmpty" => $"({j} <> '{{}}'::jsonb)",
            "eq" => Equal(right),
            "ne" => $"(({Equal(right)}) is not true)",
            "in" => Any(right),
            "nin" => $"(({Any(right)}) is not true)",
            "ncontains" => "true",
            _ => "false",
        };
    }

    /// <summary>The row a text holds, as <see cref="ConditionEvaluator.Row"/> reads it: the jsonb of its normalised text,
    /// whose names and texts are normalised once more as jsonb writes them (unescaped, as the evaluator reads them); null
    /// when the text is no JSON, or JSON jsonb cannot hold. Values other than objects never equal a row.</summary>
    private static string RowOfText(string text) =>
        $"(case when pg_input_is_valid(core.fa_normalize({text}), 'jsonb') then core.fa_normalize(core.fa_normalize({text})::jsonb::text)::jsonb end)";

    /// <summary>The row an element of a jsonb array holds: an object (normalised again, as <see cref="RowOfText"/>), or the
    /// JSON text of one.</summary>
    private static string RowOfElement(string e) =>
        $"(case jsonb_typeof({e}) when 'object' then core.fa_normalize({e}::text)::jsonb when 'string' then {RowOfText($"({e} #>> '{{}}')")} end)";

    /// <summary>SQL expression reading a jsonb field of the given kind, e.g. JsonField("r.data", "amount", Number).</summary>
    public static string JsonField(string column, string key, FieldKind kind)
    {
        var k = "'" + key.Replace("'", "''") + "'";
        return kind switch
        {
            FieldKind.Number => $"core.try_numeric({column}->>{k})",
            FieldKind.Date => $"core.try_timestamptz({column}->>{k})",
            FieldKind.Bool => $"({column}->>{k})::boolean",
            FieldKind.Uuid => $"core.try_uuid({column}->>{k})",
            FieldKind.TextArray => $"array(select jsonb_array_elements_text(case when jsonb_typeof({column}->{k}) = 'array' then {column}->{k} else '[]'::jsonb end))",
            FieldKind.UuidArray => $"array(select core.try_uuid(x) from jsonb_array_elements_text(case when jsonb_typeof({column}->{k}) = 'array' then {column}->{k} else '[]'::jsonb end) x)",
            FieldKind.Json => $"{column}->{k}",
            _ => $"({column}->>{k})",
        };
    }
}
