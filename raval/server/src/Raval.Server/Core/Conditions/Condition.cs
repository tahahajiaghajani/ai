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
/// isMe inMyGroups inMyUnit inMyUnitTree withinLastDays olderThanDays.
/// Refs: user.id, user.username, user.title, user.employeeNo, user.managerId, user.orgUnitId, user.orgUnitPath, user.groups, user.roles, user.attributes.X,
/// env.now, env.today, env.hour, env.weekday (0 = Saturday), env.ip.
/// Arrays (tags, multi-selects, a grid's rows): contains/ncontains ask what they hold — a row (an object, or its JSON text: a
/// grid's row) as a JSON value, numbers exactly, as jsonb compares them (a row jsonb cannot hold is held by none). An array is
/// no single value: eq, in, ordering and the date operators never hold for it (ne and nin always), except that an empty one
/// equals a blank value. A text that is the JSON of an array (a process variable SQL reads as text) holds rows as the array
/// does and, when the array is not empty, is no single value either. Several values given as the value (an array literal
/// or ref, or such a text) are no end of a range either: nothing orders against them.
/// Dates: a value stored as an ISO date or instant (2025-09-23, 2025-09-23T08:00:00Z) compares with a date literal — ISO,
/// or Jalali as people type it (1404/07/01, ۱۴۰۴/۰۷/۰۱, 1404/07/01 08:30) — as instants, a Jalali day being its Tehran day
/// from midnight to midnight ("&lt;= 1404/07/01" holds all through that day); a Date-kind column the same way in SQL.
/// Numbers: a JSON number (a literal, or a ref's value) equals text holding that number ("0123" is 123), other text as text;
/// an array holding such text holds the number (contains).
/// Both are rules for one value: an array, or the JSON text of a non-empty one, equals and orders against no date and no
/// number either, and the rows an array holds compare as JSON values (a date in a row is the text it is).
/// <see cref="ConditionEvaluator"/> evaluates it in memory and <see cref="ConditionSql"/> compiles it to SQL;
/// tests keep both equal (tests/ConditionTests.cs). The web app has the same evaluator (web/src/lib/conditions.ts).
/// </summary>
public static class Condition
{
    public static readonly string[] Operators =
    [
        "eq", "ne", "gt", "gte", "lt", "lte", "in", "nin", "contains", "ncontains", "startsWith", "endsWith",
        "empty", "notEmpty", "between", "isMe", "inMyGroups", "inMyUnit", "inMyUnitTree", "withinLastDays", "olderThanDays",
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
            "env.today" => JsonValue.Create(Jalali.ToTehran(NowUtc).Date.ToString("yyyy-MM-dd")),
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
        var left = name.StartsWith("user.") || name.StartsWith("env.") ? ctx.Ref(name) : field(name);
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
            // an array (tags, a multi-select, a grid's rows) is no date, no single value and no end of a range
            case "withinLastDays":
                return left is not JsonArray && AsDate(left) is { } d1 && Num(right) is { } n1 && d1 >= ctx.NowUtc.AddDays(-(double)n1);
            case "olderThanDays":
                return left is not JsonArray && AsDate(left) is { } d2 && Num(right) is { } n2 && d2 < ctx.NowUtc.AddDays(-(double)n2);
            case "in": return right is JsonArray ra && ra.Any(x => Equal(left, x));
            case "nin": return right is not JsonArray rn || !rn.Any(x => Equal(left, x));
            case "between":
                return right is JsonArray { Count: 2 } b && Orderable(left, b[0]) && Orderable(left, b[1]) && Compare(left, b[0]) >= 0 && Compare(left, b[1]) <= 0;
            case "contains":
                if (left is JsonArray la) return Holds(la, right);
                if (ArrayInText(left, right) is { } lt) return Holds(lt, right);
                return Norm(left).Contains(Norm(right), StringComparison.Ordinal);
            case "ncontains":
                if (left is JsonArray la2) return !Holds(la2, right);
                if (ArrayInText(left, right) is { } lt2) return !Holds(lt2, right);
                return !Norm(left).Contains(Norm(right), StringComparison.Ordinal);
            case "startsWith": return Norm(left).StartsWith(Norm(right), StringComparison.Ordinal);
            case "endsWith": return Norm(left).EndsWith(Norm(right), StringComparison.Ordinal);
            case "eq": return Equal(left, right);
            case "ne": return !Equal(left, right);
            // ordering needs one value on each side: a missing or empty value, or several (an array, or the JSON text of
            // one) — the row's or the literal's — is neither smaller nor larger (as in SQL and the browser)
            case "gt": return Orderable(left, right) && Compare(left, right) > 0;
            case "gte": return Orderable(left, right) && Compare(left, right) >= 0;
            case "lt": return Orderable(left, right) && Compare(left, right) < 0;
            case "lte": return Orderable(left, right) && Compare(left, right) <= 0;
            default: return false;
        }
    }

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

    /// <summary>
    /// A value as an instant (UTC): ISO and other Gregorian dates as .NET reads them (a date alone is UTC midnight), and a
    /// text whose year is 1200–1600 as a Jalali date in Tehran time (1404/07/01, 1404-07-01, ۱۴۰۴/۰۷/۰۱ and 1404/07/01 08:30
    /// alike, as RQL and the forms read them) — never as that year of the Gregorian calendar.
    /// </summary>
    public static DateTime? AsDate(JsonNode? n)
    {
        var s = Str(n);
        if (string.IsNullOrEmpty(s)) return null;
        var latin = PersianText.ToLatinDigits(s).Trim();
        if (JalaliYear(latin)) return JalaliDate(latin)?.Start ?? (Jalali.TryParse(latin, out var j) ? j : null);
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    }

    /// <summary>Whether a text (Latin digits) starts with a year of the Jalali calendar's range, 1200–1600.</summary>
    private static bool JalaliYear(string latin) =>
        latin.Length >= 4 && char.IsAsciiDigit(latin[0]) && char.IsAsciiDigit(latin[1]) && char.IsAsciiDigit(latin[2]) && char.IsAsciiDigit(latin[3])
        && string.CompareOrdinal(latin, 0, "1200", 0, 4) >= 0 && string.CompareOrdinal(latin, 0, "1600", 0, 4) <= 0;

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
    /// another one (SQL turns eq/ne with a blank side into empty/notEmpty); a number equals a number or text of that number;
    /// two texts are equal as normalised text, as a text column compares (09121234567 is not 9121234567, 1,500 not 1500).
    /// </summary>
    private static bool EqualsLoose(JsonNode? a, JsonNode? b)
    {
        if (IsBlank(a) || IsBlank(b)) return IsBlank(a) && IsBlank(b);
        if ((IsNumber(a) || IsNumber(b)) && Num(a) is { } x && Num(b) is { } y && a is JsonValue && b is JsonValue && !IsBoolean(a!) && !IsBoolean(b!))
            return x == y;
        return string.Equals(Norm(a), Norm(b), StringComparison.Ordinal);
    }

    /// <summary>
    /// Equality of eq, ne, in and nin — the one rule, which ConditionSql's own Equal compiles value by value and
    /// web/src/lib/conditions.ts's equal follows: a stored date equals a date literal on its instant or within its Jalali day
    /// (<see cref="DateOrder"/>), anything else as <see cref="EqualsLoose"/> has it (a number equals text holding it). An
    /// array (tags, a multi-select, a grid's rows) holds values but is no single value, nor is a text that is the JSON of a
    /// non-empty array (<see cref="Several"/>): it equals none — no date and no number either — and an empty array only a
    /// blank value (contains asks what it holds). ConditionSql compiles these to constants for array columns (text[] = text
    /// would fail) and leaves such texts out of text comparisons.
    /// </summary>
    private static bool Equal(JsonNode? left, JsonNode? right) =>
        !Several(left) && (DateOrder(left, right) is { } c ? c == 0 : EqualsLoose(left, right));

    /// <summary>Ordering (gt, gte, lt, lte, and each end of between) needs one value on each side: a missing or blank value,
    /// or several (<see cref="Several"/>) — the row's, or the literal's or ref's — is neither smaller nor larger, before any
    /// rule for numbers or dates (<see cref="Compare"/>). SQL could not order a typed column against an array at all.</summary>
    private static bool Orderable(JsonNode? left, JsonNode? right) => !IsBlank(left) && !IsBlank(right) && !Several(left) && !Several(right);

    /// <summary>Several values: a non-empty array, or a text that is the JSON of one (<see cref="ArrayText"/>). A process's
    /// variable holding an array reaches memory as the array (ProcessEngine.InstanceField) and SQL as its JSON text
    /// (ProcessQueries.InstanceColumn); both are several values. ConditionSql asks it of literals.</summary>
    internal static bool Several(JsonNode? n) => n is JsonArray { Count: > 0 } || ArrayText(n) is { Count: > 0 };

    /// <summary>
    /// Whether an array holds <paramref name="value"/>. A row — an object, or its JSON text — is held when an element is the
    /// same JSON value (<see cref="SameJson"/>): a grid's rows, which SQL reads as jsonb text ({"price": 1}) and automation's
    /// runs as compact JSON ({"price":1}), match whatever the order of their cells, the spacing or the form of their numbers
    /// (ConditionSql compares them as jsonb). A row jsonb cannot hold (<see cref="Storable"/>) is held by none and an element
    /// jsonb cannot hold holds none, as SQL can read neither. Other values are held as <see cref="EqualsLoose"/> has it.
    /// </summary>
    private static bool Holds(JsonArray elements, JsonNode? value) =>
        Row(value) is { } row
            ? Storable(row) && elements.Any(x => Row(x) is { } r && Storable(r) && SameJson(r, row))
            : elements.Any(x => EqualsLoose(x, value));

    /// <summary>
    /// The elements of a text that is the JSON of an array, as ConditionSql reads such a text (normalised, then as jsonb): a
    /// process's variables reach SQL as their JSON text (ProcessQueries.InstanceColumn) and memory as JSON
    /// (ProcessEngine.InstanceField). Null for any other value, and for JSON jsonb cannot hold, which SQL reads as text.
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
    /// A JSON number as PostgreSQL's numeric holds it, which is how jsonb compares numbers: exactly, by its sign, its
    /// significant digits and the place of the first one (1.0 is 1 and -0 is 0; 1e400 is not 2e400, nor is a 32-digit
    /// reference the one after it). <see cref="Parse"/> gives null for a number numeric cannot hold: more than 131072
    /// digits before the point, more than 16383 after it as written, or an exponent beyond ±1073741823 (numeric_in).
    /// </summary>
    private readonly record struct ExactNumber(bool Negative, string Digits, long Place)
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
    }

    private static bool IsBoolean(JsonNode n) => n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    private static bool IsNumber(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.Number;

    private static readonly Regex IsoDay = new("^[0-9]{4}-[0-9]{2}-[0-9]{2}", RegexOptions.CultureInvariant);

    /// <summary>
    /// A value as date fields store it — written as an ISO date or instant (2025-10-07, 2025-10-07T10:00:00Z) of the
    /// Gregorian calendar, not with a Jalali year (1200–1600) — as its instant (a date alone is UTC midnight); null for other
    /// values, an array or the JSON text of one among them. <see cref="ConditionSql"/> recognises text holding one the same
    /// way (<c>isStored</c>), web/src/lib/conditions.ts too.
    /// </summary>
    public static DateTime? StoredDate(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        var s = v.GetValue<string>();
        if (!IsoDay.IsMatch(s) || JalaliYear(s)) return null;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    }

    /// <summary>A literal (or a ref's value) as a date: a Jalali day or time (<see cref="JalaliDate"/>), or an ISO date or
    /// instant (<see cref="StoredDate"/>; a date alone is its UTC midnight, as date fields read it); null when it is no date.</summary>
    public static ConditionDate? DateLiteral(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.String) return null;
        if (JalaliDate(v.GetValue<string>()) is { } j) return j;
        return StoredDate(n) is { } t ? new ConditionDate(t, null) : null;
    }

    /// <summary>
    /// A stored date (the row's value) against a date literal, as instants: before (-1), within the literal's Jalali day or on
    /// its instant (0), after it (1) — so «&lt;= ۱۴۰۴/۰۷/۰۱» holds all through that Tehran day, for an instant and for the date
    /// 2025-09-23 alike. Null when the two are not a stored date and a date.
    /// </summary>
    private static int? DateOrder(JsonNode? value, JsonNode? literal) =>
        StoredDate(value) is { } t && DateLiteral(literal) is { } d ? d.Order(t) : null;

    /// <summary>Ordering of the row's value against a literal, once <see cref="Orderable"/>: numbers (or text of numbers) as
    /// numbers, a stored date against a date literal as instants (<see cref="DateOrder"/>), other text by code points — as a
    /// text column orders in SQL and as web/src/lib/conditions.ts does (1404/7/5 or 10/2/2025 in a text field are text).</summary>
    private static int Compare(JsonNode? a, JsonNode? b)
    {
        if (Num(a) is { } x && Num(b) is { } y) return x.CompareTo(y);
        if (DateOrder(a, b) is { } c) return c;
        return string.CompareOrdinal(Norm(a), Norm(b));
    }
}

/// <summary>Kinds of a field as SQL sees it (decides casts and comparisons).</summary>
public enum FieldKind { Text, Number, Date, Bool, Uuid, TextArray, UuidArray, Json }

/// <summary>
/// Compiles a condition to a SQL boolean expression with Dapper parameters, for WHERE/FILTER/CASE contexts.
/// Comparisons are emitted plainly (so PostgreSQL can use indexes on large tables); a comparison with NULL
/// yields NULL, which WHERE treats as false, and every negation is written "(x) is not true", so the result
/// agrees with <see cref="ConditionEvaluator"/> (tests/Core/ConditionTests.cs). Do not SELECT it as a value.
/// </summary>
public sealed class ConditionSql
{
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

        if (name.StartsWith("user.") || name.StartsWith("env."))
        {
            // no row column involved: decide now
            var bound = ConditionEvaluator.Evaluate(o, _ => null, _ctx);
            return bound ? "true" : "false";
        }
        if (_resolve(name) is not { } f) return "false";
        var (col, kind) = f;
        string P(object? v) { var p = $"{_prefix}{_n++}"; _args.Add(p, v); return "@" + p; }
        string Typed(JsonNode? v) => kind switch
        {
            FieldKind.Number => P(ConditionEvaluator.Num(v)) + "::numeric",
            FieldKind.Date => P(ConditionEvaluator.AsDate(v)) + "::timestamptz",
            FieldKind.Bool => P(ConditionEvaluator.Str(v) == "true") + "::boolean",
            FieldKind.Uuid => P(Guid.TryParse(ConditionEvaluator.Str(v), out var g) ? g : null) + "::uuid",
            _ => "core.fa_normalize(" + P(ConditionEvaluator.Str(v)) + ")",
        };
        var lhs = kind is FieldKind.Text ? $"core.fa_normalize({col})" : col;
        // an array column (tags, a multi-select, a grid's rows) holds values but is no single value: it equals none (only a
        // blank one while empty), orders against none and is no date, as ConditionEvaluator.Equal and Orderable have it
        var isArray = kind is FieldKind.TextArray or FieldKind.UuidArray;
        var emptyArray = $"coalesce(cardinality({col}), 0) = 0";
        // nor is a text that is the JSON of a non-empty array (a process variable, read as text; ConditionEvaluator.Several):
        // text comparisons leave it out — those with a value that could be such a text (eq, in) and every ordering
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
        // text holding a stored date (ConditionEvaluator.StoredDate: ISO, a Gregorian year) is compared with a date literal
        // as that instant (a date alone at UTC midnight), other text as text; the JSON text of an array never starts so, so
        // it is no stored date (and Ordered's present leaves it out of every ordering)
        var asText = $"{col}::text";
        var stored = $"core.try_timestamptz(case when length({asText}) = 10 then {asText} || 'T00:00:00Z' else {asText} end)";
        var isStored = $"({asText} ~ '^[0-9]{{4}}-[0-9]{{2}}-[0-9]{{2}}' and {asText} !~ '^1([2-5][0-9][0-9]|600)' and {stored} is not null)";
        // ordering as the evaluator does it (ConditionEvaluator.Orderable, then Compare): a blank value on either side, an
        // array column or a text that is the JSON of a non-empty array never compares, nor does a literal that is several
        // values (an array, or such a text); then text holding numbers compares as numbers, a stored date against a date
        // literal as instants, other text by code points (collate "C" is the evaluator's ordinal order, whatever the
        // database's collation)
        string Ordered(string cmp, JsonNode? v)
        {
            if (ConditionEvaluator.IsBlank(v) || ConditionEvaluator.Several(v) || isArray) return "false";
            if (kind == FieldKind.Date && ConditionEvaluator.DateLiteral(v) is { } date) return Dated(col, cmp, date);
            if (kind != FieldKind.Text) return $"({lhs} {cmp} {Typed(v)})";
            var present = $"(coalesce({col}::text ~ '[^[:space:]]', false) and {NotSeveral()})";
            var text = $"(core.fa_normalize({col}) collate \"C\" {cmp} core.fa_normalize({P(ConditionEvaluator.Str(v))}) collate \"C\")";
            if (ConditionEvaluator.Num(v) is { } n)
                return $"({present} and case when core.try_numeric({col}::text) is not null then core.try_numeric({col}::text) {cmp} {P(n)}::numeric else {text} end)";
            if (ConditionEvaluator.DateLiteral(v) is { } d)
                return $"({present} and case when {isStored} then {Dated(stored, cmp, d)} else {text} end)";
            return $"({present} and {text})";
        }
        // a number (a JSON number: a literal, or a person's attribute imported from a spreadsheet cell) against text: text
        // holding a number equals it as that number, other text compares as text — the evaluator's EqualsLoose (a branch
        // code "0123" equals the attribute 123; the text "0123" still is not "123")
        decimal? NumberOf(JsonNode? v) => v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number ? ConditionEvaluator.Num(v) : null;
        // values eq/ne/in/nin compare by a rule of their own on this column (Equal below): a date literal, a number against text
        bool Special(JsonNode? v) =>
            !ConditionEvaluator.IsBlank(v) && ((kind is FieldKind.Date or FieldKind.Text && ConditionEvaluator.DateLiteral(v) is not null)
                                               || (kind == FieldKind.Text && NumberOf(v) is not null));
        // equality of eq/ne/in/nin as the evaluator's Equal, one value at a time: a blank value is IS EMPTY (an empty array
        // too); an array column equals nothing else; a date literal as Dated, a number against text as above; a value that
        // could be the JSON text of an array leaves such texts out (NotSeveral) — a date literal or a number never could, and
        // text holding a number or a stored date is no JSON array either
        string Equal(JsonNode? v)
        {
            if (ConditionEvaluator.IsBlank(v)) return Compile(new JsonObject { ["field"] = name, ["op"] = "empty" });
            if (isArray) return "false";
            var d = ConditionEvaluator.DateLiteral(v);
            if (kind == FieldKind.Date && d is { } date) return Dated(col, "=", date);
            if (kind == FieldKind.Text && d is { } dt)
                return $"(case when {isStored} then {Dated(stored, "=", dt)} else {lhs} = {Typed(v)} end)";
            if (kind == FieldKind.Text && NumberOf(v) is { } n)
                return $"(case when core.try_numeric({col}::text) is not null then core.try_numeric({col}::text) = {P(n)}::numeric else {lhs} = {Typed(v)} end)";
            if (kind == FieldKind.Text && LikeArray(v)) return $"(({lhs} = {Typed(v)}) and {NotSeveral()})";
            return $"({lhs} = {Typed(v)})";
        }

        switch (op)
        {
            // text of spaces only is empty, as the evaluator's IsBlank reads it
            case "empty":
                return kind switch
                {
                    FieldKind.Text => $"(coalesce({col}::text ~ '[^[:space:]]', false) is not true)",
                    FieldKind.TextArray or FieldKind.UuidArray => $"coalesce(cardinality({col}), 0) = 0",
                    _ => $"{col} is null",
                };
            case "notEmpty":
                return kind switch
                {
                    FieldKind.Text => $"coalesce({col}::text ~ '[^[:space:]]', false)",
                    FieldKind.TextArray or FieldKind.UuidArray => $"coalesce(cardinality({col}), 0) > 0",
                    _ => $"{col} is not null",
                };
            case "isMe": return $"{col}::text = {P(_ctx.UserId.ToString())}";
            case "inMyGroups": return $"{col}::text = any({P(_ctx.Groups.Select(g => g.ToString()).ToArray())})";
            case "inMyUnit": return _ctx.OrgUnitId is { } u ? $"{col}::text = {P(u.ToString())}" : "false";
            case "inMyUnitTree":
                if (_ctx.OrgUnitId is not { } tu) return "false";
                return kind == FieldKind.UuidArray
                    ? $"{P(tu)}::uuid = any({col})"
                    : $"exists (select 1 from iam.org_units ou where ou.id::text = {col}::text and {P(tu)}::uuid = any(ou.path))";
            case "withinLastDays":
                if (isArray) return "false";
                return $"{col} >= {P(_ctx.NowUtc.AddDays(-(double)(ConditionEvaluator.Num(right) ?? 0)))}::timestamptz";
            case "olderThanDays":
                if (isArray) return "false";
                return $"{col} < {P(_ctx.NowUtc.AddDays(-(double)(ConditionEvaluator.Num(right) ?? 0)))}::timestamptz";
            case "in":
            case "nin":
            {
                var items = right as JsonArray ?? [];
                string expr;
                // an array column equals no value but a blank one (Equal), and only while it is empty
                if (isArray) expr = items.Any(ConditionEvaluator.IsBlank) ? emptyArray : "false";
                // a date column, or a date literal or a number against text among the values, or a blank one (which is IS EMPTY:
                // a missing value or text of spaces, which the list below would not find, nor a null number or uuid):
                // each value as eq compares it
                else if (kind == FieldKind.Date || items.Any(Special) || items.Any(ConditionEvaluator.IsBlank))
                    expr = items.Count == 0 ? "false" : "(" + string.Join(" or ", items.Select(Equal)) + ")";
                else
                {
                    string list = kind switch
                    {
                        FieldKind.Number => P(items.Select(ConditionEvaluator.Num).Where(x => x is not null).Select(x => x!.Value).ToArray()) + "::numeric[]",
                        FieldKind.Uuid => P(items.Select(x => Guid.TryParse(ConditionEvaluator.Str(x), out var g) ? g : Guid.Empty).ToArray()) + "::uuid[]",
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
                string Held(string rows) => row is not null && ConditionEvaluator.Storable(row) ? $"{P(row.ToJsonString())}::jsonb = any({rows})" : "false";
                string expr = kind switch
                {
                    FieldKind.TextArray when row is not null => Held($"select {RowOfText("x")} from unnest({col}) x"),
                    // a JSON number is held by an element holding that number ("0123" holds 123), other elements as text —
                    // the evaluator's Holds compares elements as EqualsLoose, as Equal does without dates
                    FieldKind.TextArray when NumberOf(right) is { } number =>
                        $"exists (select 1 from unnest({col}) x where case when core.try_numeric(x) is not null then core.try_numeric(x) = {P(number)}::numeric " +
                        $"else core.fa_normalize(x) = core.fa_normalize({P(ConditionEvaluator.Str(right))}) end)",
                    FieldKind.TextArray => $"core.fa_normalize({P(ConditionEvaluator.Str(right))}) = any(select core.fa_normalize(x) from unnest({col}) x)",
                    FieldKind.UuidArray when row is not null => "false",
                    FieldKind.UuidArray => $"{P(Guid.TryParse(ConditionEvaluator.Str(right), out var g) ? g : Guid.Empty)}::uuid = any({col})",
                    // a text that is the JSON of an array (a process variable, read as text) holds rows as the array does
                    // (ConditionEvaluator.ArrayInText); other text holds the row's text, as any text
                    FieldKind.Text or FieldKind.Json when row is not null =>
                        $"(select case when jsonb_typeof(j.v) = 'array' then {Held($"select {RowOfElement("e")} from jsonb_array_elements(j.v) e")} " +
                        $"else strpos(j.t, core.fa_normalize({P(ConditionEvaluator.Str(right))})) > 0 end " +
                        $"from (select n.t, case when pg_input_is_valid(n.t, 'jsonb') then n.t::jsonb end as v from (select core.fa_normalize({col}::text) as t) n) j)",
                    _ => $"strpos(core.fa_normalize({col}::text), core.fa_normalize({P(ConditionEvaluator.Str(right))})) > 0",
                };
                return op == "contains" ? $"({expr})" : $"(({expr}) is not true)";
            }
            case "startsWith":
                return $"starts_with(core.fa_normalize({col}::text), core.fa_normalize({P(ConditionEvaluator.Str(right))}))";
            case "endsWith":
                return $"(right(core.fa_normalize({col}::text), length(core.fa_normalize({P(ConditionEvaluator.Str(right))}))) = core.fa_normalize({P(ConditionEvaluator.Str(right))}))";
            case "eq":
                return Equal(right);
            // the negation of eq, as the evaluator's !Equal: a missing value differs from every value — also from one the
            // column's type cannot read (an array, or text that is no date on a Date column), which Typed makes null and
            // "is distinct from" would find equal to a missing value
            case "ne":
                if (ConditionEvaluator.IsBlank(right)) return Compile(new JsonObject { ["field"] = name, ["op"] = "notEmpty" });
                return $"(({Equal(right)}) is not true)";
            case "gt": return Ordered(">", right);
            case "gte": return Ordered(">=", right);
            case "lt": return Ordered("<", right);
            case "lte": return Ordered("<=", right);
            default: return "false";
        }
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
