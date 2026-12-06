using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Validation;

public sealed record FieldMode(bool Visible, bool Required, bool ReadOnly)
{
    public bool Editable => Visible && !ReadOnly;
}

/// <summary>
/// Server copy of the browser's form logic (web/src/components/forms/FormRenderer.tsx: <c>exprScope</c>,
/// <c>fieldMode</c>, <c>applyCalcs</c>, <c>validateForm</c>). Every rule, fallback and message here has its twin
/// there; change both together. Validation returns one Persian message per field key.
/// </summary>
public sealed class FormValidator(ExprRunner expr)
{
    // ------------------------------------------------------------------ scope (variables of expressions)

    /// <summary>Default of a missing value in expressions: "" for text-like fields, [] for lists, otherwise null.</summary>
    public static JsonNode? MissingValue(string type) =>
        FieldTypes.TextLike.Contains(type) ? JsonValue.Create("") : FieldTypes.Arrays.Contains(type) ? new JsonArray() : null;

    /// <summary><see cref="MissingValue(string)"/> of a field (a lookup of several records is a list).</summary>
    public static JsonNode? MissingValue(FieldDef f) => f.IsList ? new JsonArray() : MissingValue(f.Type);

    /// <summary>The data with every field present (missing or null values replaced by <see cref="MissingValue"/>), and the
    /// variables of the context (<see cref="ExprContext"/>: the person and the day; none given, no person).</summary>
    public static JsonObject Scope(ParsedSchema schema, JsonObject data, ExprContext? context = null)
    {
        var scope = new JsonObject();
        foreach (var (k, v) in data) scope[k] = v?.DeepClone();
        foreach (var f in schema.Fields)
            if (!scope.TryGetPropertyValue(f.Key, out var v) || v is null) scope[f.Key] = MissingValue(f);
        (context ?? ExprContext.Anonymous()).AddTo(scope);
        return scope;
    }

    private static readonly ConditionalWeakTable<ParsedSchema, StrongBox<bool>> PersonUse = new();

    /// <summary>Whether an expression of the form reads the person (<see cref="ExprContext.PersonVariables"/> or a helper that
    /// reads them): only then is their context loaded (<see cref="ExprContext.Load"/>); the day needs no database.</summary>
    public static bool NeedsPerson(ParsedSchema schema) => PersonUse.GetValue(schema, s =>
    {
        static bool Reads(string? source) => !string.IsNullOrWhiteSpace(source) && ExprRunner.Compile(source) is var c
            && (c.Identifiers.Any(ExprContext.PersonVariables.Contains)
                || c.Calls.Any(h => ExprContext.Reads.TryGetValue(h, out var v) && ExprContext.PersonVariables.Contains(v)));
        static bool Field(FieldDef f) => Reads(f.VisibleIf) || Reads(f.RequiredIf) || Reads(f.ReadOnlyIf) || Reads(f.Calc)
            || Reads(f.Validation?.Expr) || Reads(f.DefaultExpr) || (f.Components ?? []).Any(Field);
        return new StrongBox<bool>(s.Entries.Any(e => Field(e.Field) || e.ContainerConditions.Any(Reads)));
    }).Value;

    /// <summary>Types a default expression fills (not computed ones, files, tables or lookups); web: takesDefaultExpr.</summary>
    public static bool TakesDefaultExpr(string type) =>
        !FieldTypes.Computed.Contains(type) && !FieldTypes.Files.Contains(type) && type is not ("grid" or "lookup");

    /// <summary>
    /// The values a new record starts with (web: formDefaults): a field's default expression, evaluated once for the person
    /// who creates it (<paramref name="context"/>) in the order of the form — each reads the defaults before it — when it gives
    /// a value of the field's type, otherwise its fixed default. The server decides them on create: the browser's were a
    /// preview, and a field the person may not change keeps what is decided here.
    /// </summary>
    public JsonObject Defaults(ParsedSchema schema, ExprContext? context = null)
    {
        var o = new JsonObject();
        foreach (var f in schema.Fields)
        {
            if (FieldTypes.Computed.Contains(f.Type)) continue;
            JsonNode? computed = null;
            if (!string.IsNullOrWhiteSpace(f.DefaultExpr) && TakesDefaultExpr(f.Type)
                && DefaultValue(f, expr.TryEval(f.DefaultExpr, ExprRunner.From(Scope(schema, o, context)), null)) is { } v
                && !Empty(v) && CheckType(f, v) is null)
                computed = v;
            if (computed is not null) o[f.Key] = computed;
            else if (f.Default is not null) o[f.Key] = ValueNormalizer.Normalize(f, f.Default);
        }
        return o;
    }

    /// <summary>A default expression's value as its field takes it (web: defaultValue in FormRenderer.tsx): a person, group or
    /// unit only from a value of its kind — currentUser() fills a person field, currentUnit() a unit field, never the other —
    /// or an id; a list of people keeps the people in it ([currentUser()] without a person is empty); others normalized.</summary>
    private static JsonNode? DefaultValue(FieldDef f, JsonNode? v)
    {
        if (!FieldTypes.Principals.Contains(f.Type)) return ValueNormalizer.Normalize(f, v);
        var kind = f.Type switch { "group" => "group", "orgUnit" => "org_unit", _ => "user" };
        bool Fits(JsonNode? x) => x is JsonObject o ? (J.Str(o, "type") ?? kind) == kind : x is JsonValue;
        if (f.Type != "users") return Fits(v) && ValueNormalizer.Normalize(f, v) is JsonObject one ? one : null;
        var people = v is JsonArray a ? a.Where(Fits) : Fits(v) ? [v] : [];
        var normalized = ValueNormalizer.Normalize(f, new JsonArray(people.Select(x => x?.DeepClone()).ToArray())) as JsonArray ?? [];
        return new JsonArray(normalized.OfType<JsonObject>().Select(x => (JsonNode?)x.DeepClone()).ToArray());
    }

    public static JsonObject RowScope(FieldDef grid, JsonNode? row)
    {
        var scope = new JsonObject();
        if (row is JsonObject o) foreach (var (k, v) in o) scope[k] = v?.DeepClone();
        foreach (var c in grid.Components ?? [])
            if (!scope.TryGetPropertyValue(c.Key, out var v) || v is null) scope[c.Key] = MissingValue(c);
        return scope;
    }

    // ------------------------------------------------------------------ field modes

    /// <summary>Whether every container around the field is visible.</summary>
    public bool ParentVisible(FieldEntry e, JsonObject scope) =>
        e.ContainerConditions.All(c => expr.TryTruthy(c, ExprRunner.From(scope), true));

    public FieldMode Mode(FieldDef f, JsonObject scope, IReadOnlyDictionary<string, string>? states, bool readOnly = false, bool parentVisible = true)
    {
        var s = states is not null && states.TryGetValue(f.Key, out var st) ? st : null;
        var vars = ExprRunner.From(scope);
        var visible = !parentVisible ? false
            : s == "hidden" ? false
            : f.Type == "hidden" ? false
            : string.IsNullOrWhiteSpace(f.VisibleIf) || expr.TryTruthy(f.VisibleIf, vars, true);
        var forcedEditable = s is "editable" or "required";
        // a field a lookup fills is derived from the chosen record, as a calculation is from the form
        var computed = FieldTypes.Computed.Contains(f.Type) || f.FilledBy is not null;
        var ro = readOnly || computed || s == "readonly" ||
                 (!forcedEditable && !string.IsNullOrWhiteSpace(f.ReadOnlyIf) && expr.TryTruthy(f.ReadOnlyIf, vars, false));
        var required = !ro && visible && (s == "required" || f.Required ||
                       (!string.IsNullOrWhiteSpace(f.RequiredIf) && expr.TryTruthy(f.RequiredIf, vars, false)));
        return new FieldMode(visible, required, ro);
    }

    public FieldMode Mode(FieldEntry e, JsonObject scope, IReadOnlyDictionary<string, string>? states, bool readOnly = false) =>
        Mode(e.Field, scope, states, readOnly, ParentVisible(e, scope));

    // ------------------------------------------------------------------ calculations

    /// <summary>Grid row calculations, then the form's calc fields until values settle (at most three passes).</summary>
    public JsonObject ApplyCalcs(ParsedSchema schema, JsonObject data, ExprContext? context = null)
    {
        var next = Clone(data);
        foreach (var g in schema.Fields.Where(f => f.Type == "grid" && f.Components?.Any(c => !string.IsNullOrWhiteSpace(c.Calc)) == true))
        {
            if (next[g.Key] is not JsonArray rows) continue;
            var scope = Scope(schema, next, context);
            var updated = new JsonArray();
            foreach (var row in rows)
            {
                var r = row is JsonObject ro ? Clone(ro) : new JsonObject();
                foreach (var c in g.Components!.Where(c => !string.IsNullOrWhiteSpace(c.Calc)))
                {
                    var rs = RowScope(g, r);
                    var extra = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
                    foreach (var (k, v) in rs) extra[k] = v;
                    extra["row"] = rs;
                    r[c.Key] = expr.TryEval(c.Calc, ExprRunner.From(scope, extra), null);
                }
                updated.Add(r);
            }
            if (!JsonNode.DeepEquals(updated, next[g.Key])) next[g.Key] = updated;
        }
        var calcs = schema.Fields.Where(f => !string.IsNullOrWhiteSpace(f.Calc) && f.Type != "grid").ToList();
        if (calcs.Count == 0) return next;
        for (var pass = 0; pass < 3; pass++)
        {
            var changed = false;
            foreach (var f in calcs)
            {
                var v = expr.TryEval(f.Calc, ExprRunner.From(Scope(schema, next, context)), null);
                if (!JsonNode.DeepEquals(v, next[f.Key]))
                {
                    next[f.Key] = v;
                    changed = true;
                }
            }
            if (!changed) break;
        }
        return next;
    }

    // ------------------------------------------------------------------ validation

    public static bool Empty(JsonNode? v) => v switch
    {
        null => true,
        JsonValue x when x.GetValueKind() == JsonValueKind.Null => true,
        JsonValue x when x.GetValueKind() == JsonValueKind.String => x.GetValue<string>().Trim().Length == 0,
        JsonArray a => a.Count == 0,
        _ => false,
    };

    private static bool IsTrue(JsonNode? v) => v is JsonValue x && x.GetValueKind() == JsonValueKind.True;

    public static string Required(FieldDef f) => $"«{f.Label}» لازم است.";

    /// <summary>Same rules as the web's validateForm. <paramref name="skip"/>: keys not checked (masked values the person did not change).</summary>
    public Dictionary<string, string[]> Validate(ParsedSchema schema, JsonObject data, IReadOnlyDictionary<string, string>? states, IReadOnlySet<string>? skip = null,
        ExprContext? context = null)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        var scope = Scope(schema, data, context);
        foreach (var e in schema.Entries)
        {
            var f = e.Field;
            var m = Mode(e, scope, states);
            if (!m.Visible || m.ReadOnly) continue;
            if (skip is not null && skip.Contains(f.Key)) continue;
            var v = data[f.Key];
            if (m.Required && (f.Type == "checkbox" ? !IsTrue(v) : Empty(v)))
            {
                errors[f.Key] = [Required(f)];
                continue;
            }
            // an empty list still has to reach the designer's minimum (read as no items)
            if (Empty(v) && !HasMinItems(f)) continue;
            var err = CheckValue(f, Empty(v) ? new JsonArray() : v!, scope);
            if (err is not null) errors[f.Key] = [err];
        }
        return errors;
    }

    /// <summary>A list-valued field (grid, multiselect, checkboxes, users, files) with a minimum number of rows or items:
    /// the minimum holds when the value is empty too, whether or not the field is required (web: minItems).</summary>
    public static bool HasMinItems(FieldDef f) =>
        f.IsList && ((f.Type == "grid" && f.MinRows > 0) || f.Validation?.Min > 0);

    public string? CheckValue(FieldDef f, JsonNode v, JsonObject scope) =>
        CheckType(f, v) ?? (f.Type == "grid" ? CheckGrid(f, (JsonArray)v, scope) : CheckRules(f, v, scope));

    // ECMAScript: \d and \s mean what they mean in the browser (ASCII digits only)
    private const RegexOptions Js = RegexOptions.ECMAScript | RegexOptions.CultureInvariant;
    private static readonly Regex EmailRe = new(@"^[^\s@]+@[^\s@]+\.[^\s@]+$", Js);
    private static readonly Regex PhoneRe = new(@"^\+?\d{4,15}$", Js);
    private static readonly Regex TimeRe = new(@"^([01]\d|2[0-3]):[0-5]\d(:[0-5]\d)?$", Js);
    private static readonly Regex DateRe = new(@"^\d{4}-\d{2}-\d{2}$", Js);
    private static readonly Regex DateTimeRe = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}", Js);

    /// <summary>String(v) of JavaScript for scalars.</summary>
    private static string JsString(JsonNode? v) => v switch
    {
        null => "",
        JsonValue x when x.GetValueKind() == JsonValueKind.String => x.GetValue<string>(),
        JsonValue x when x.GetValueKind() == JsonValueKind.True => "true",
        JsonValue x when x.GetValueKind() == JsonValueKind.False => "false",
        JsonValue x when x.GetValueKind() == JsonValueKind.Number => x.ToJsonString(),
        JsonArray a => string.Join(",", a.Select(JsString)),
        _ => "[object Object]",
    };

    private static string Str(JsonNode? v) => v is JsonValue x && x.GetValueKind() == JsonValueKind.String ? x.GetValue<string>() : "";

    private static string Digits(JsonNode? v) => PersianText.ToLatinDigits(JsString(v)).Replace(" ", "").Replace("-", "");

    /// <summary>Number(enDigits(String(v)).replace(/[,٬]/g, "")) when finite.</summary>
    public static double? JsNumber(JsonNode? v)
    {
        if (v is JsonValue x && x.GetValueKind() == JsonValueKind.Number) return J.Double(x) is var n && double.IsFinite(n) ? n : null;
        if (v is JsonArray or JsonObject) return null;
        var s = PersianText.ToLatinDigits(JsString(v)).Replace(",", "").Replace("٬", "").Trim();
        if (s.Length == 0) return 0;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
    }

    public static bool IsIsoDate(string s) =>
        DateRe.IsMatch(s) && DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Years a date may have: 1800–2299 (≈ Jalali 1179–1678). A mistyped Jalali date can overflow into a valid ISO
    /// date centuries away («1405/09/101405/09/12» → 2304-07-12), which is no date anyone means.</summary>
    public static bool PlausibleYear(string iso) => iso.Length >= 4 && int.TryParse(iso[..4], out var y) && y is >= 1800 and <= 2299;

    /// <summary>An ISO date and time: with "Z" or an offset the instant it names, without one Tehran's wall clock
    /// (<see cref="TehranClock.TryParseInstant"/>).</summary>
    public static bool IsIsoDateTime(string s) => DateTimeRe.IsMatch(s) && TehranClock.TryParseInstant(s, out _);

    private static bool InOptions(FieldDef f, JsonNode? v) => f.Options!.Any(o => o.Value == JsString(v));

    private const string ChoiceError = "گزینهٔ انتخاب‌شده معتبر نیست.";
    private const string ValueError = "مقدار درست نیست.";

    /// <summary>Types whose value is one scalar: a list or an object is never theirs (String(["x"]) is "x", so it would
    /// pass the type's check and slip past the rules and the unique check).</summary>
    private static readonly HashSet<string> OneValue =
    [
        "text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
        "number", "currency", "percent", "rating", "slider", "date", "datetime", "time", "select", "radio", "checkbox", "switch",
    ];

    /// <summary>The message of a value that is not of the field's type.</summary>
    public static string TypeError(string type) => type switch
    {
        "number" or "currency" or "percent" or "rating" or "slider" => "عدد درست نیست.",
        "nationalCode" => "کد ملی درست نیست.",
        "legalId" => "شناسهٔ ملی درست نیست.",
        "sheba" => "شمارهٔ شبا درست نیست.",
        "card" => "شمارهٔ کارت درست نیست.",
        "mobile" => "شمارهٔ همراه درست نیست.",
        "postalCode" => "کد پستی درست نیست.",
        "email" => "ایمیل درست نیست.",
        "phone" => "شمارهٔ تلفن درست نیست.",
        "date" => "تاریخ درست نیست.",
        "datetime" => "تاریخ و ساعت درست نیست.",
        "time" => "ساعت درست نیست.",
        "select" or "radio" or "multiselect" or "checkboxes" => ChoiceError,
        _ => ValueError,
    };

    public static string? CheckType(FieldDef f, JsonNode v)
    {
        if (v is JsonArray or JsonObject && OneValue.Contains(f.Type)) return TypeError(f.Type);
        switch (f.Type)
        {
            case "text" or "textarea" or "richtext":
                if (v is JsonValue t && t.GetValueKind() is JsonValueKind.True or JsonValueKind.False) return ValueError;
                break;
            case "checkbox" or "switch":
                if (v is not JsonValue b || b.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return ValueError;
                break;
            case "number" or "currency" or "percent" or "rating" or "slider":
                if (v is not JsonValue || JsNumber(v) is null) return "عدد درست نیست.";
                break;
            case "nationalCode": if (!IranValidators.NationalCode(JsString(v))) return "کد ملی درست نیست."; break;
            case "legalId": if (!IranValidators.LegalNationalId(JsString(v))) return "شناسهٔ ملی درست نیست."; break;
            case "sheba": if (!IranValidators.Sheba(JsString(v))) return "شمارهٔ شبا درست نیست."; break;
            case "card": if (!IranValidators.CardNumber(JsString(v))) return "شمارهٔ کارت درست نیست."; break;
            case "mobile": if (!IranValidators.Mobile(JsString(v))) return "شمارهٔ همراه درست نیست."; break;
            case "postalCode": if (!IranValidators.PostalCode(JsString(v))) return "کد پستی درست نیست."; break;
            case "email": if (!EmailRe.IsMatch(Str(v))) return "ایمیل درست نیست."; break;
            case "phone": if (!PhoneRe.IsMatch(Digits(v))) return "شمارهٔ تلفن درست نیست."; break;
            case "date": if (!IsIsoDate(Str(v)) || !PlausibleYear(Str(v))) return "تاریخ درست نیست."; break;
            case "datetime": if (!IsIsoDateTime(Str(v)) || !PlausibleYear(Str(v))) return "تاریخ و ساعت درست نیست."; break;
            case "time": if (!TimeRe.IsMatch(Str(v))) return "ساعت درست نیست."; break;
            case "select" or "radio":
                if (f.HasStaticOptions && !InOptions(f, v)) return ChoiceError;
                break;
            case "multiselect" or "checkboxes":
                if (v is not JsonArray items || items.Any(x => x is not JsonValue)) return ChoiceError;
                if (f.HasStaticOptions && items.Any(x => !InOptions(f, x))) return ChoiceError;
                break;
            case "grid":
                if (v is not JsonArray) return "مقدار جدول درست نیست.";
                break;
            // a record is an object {value, label, recordId}; several records a list of them
            case "lookup":
                if (f.Multiple ? v is not JsonArray refs || refs.Any(x => x is not JsonObject) : v is not JsonObject) return ValueError;
                break;
        }
        return null;
    }

    public string? CheckRules(FieldDef f, JsonNode v, JsonObject scope)
    {
        var val = f.Validation;
        if (val is null) return null;
        if (v is JsonArray arr)
        {
            if (val.Min is { } cmin && arr.Count < cmin) return $"دست‌کم {FaNum(cmin)} مورد انتخاب کنید.";
            if (val.Max is { } cmax && arr.Count > cmax) return $"حداکثر {FaNum(cmax)} مورد مجاز است.";
        }
        else
        {
            var n = JsNumber(v);
            if (val.Min is { } min && n is { } n1 && n1 < min) return $"حداقل {FaNum(min)} است.";
            if (val.Max is { } max && n is { } n2 && n2 > max) return $"حداکثر {FaNum(max)} است.";
            var s = Str(v);
            if (val.MinLength is { } minL && s.Length < minL) return $"دست‌کم {FaNum(minL)} نویسه لازم است.";
            if (val.MaxLength is { } maxL && s.Length > maxL) return $"حداکثر {FaNum(maxL)} نویسه مجاز است.";
            if (!string.IsNullOrEmpty(val.Pattern) && s.Length > 0 && Pattern(val.Pattern) is { } re)
            {
                bool ok;
                try { ok = re.IsMatch(PersianText.ToLatinDigits(s)); } catch (RegexMatchTimeoutException) { ok = false; }
                if (!ok) return val.PatternMessage ?? "قالب مقدار درست نیست.";
            }
        }
        if (!string.IsNullOrWhiteSpace(val.Expr))
        {
            var extra = new Dictionary<string, JsonNode?> { ["value"] = v };
            if (!expr.TryTruthy(val.Expr, ExprRunner.From(scope, extra), true)) return val.ExprMessage ?? "مقدار پذیرفته نیست.";
        }
        return null;
    }

    private string? CheckGrid(FieldDef f, JsonArray rows, JsonObject scope)
    {
        if (f.MinRows is { } minR && rows.Count < minR) return $"دست‌کم {FaNum(minR)} ردیف لازم است.";
        if (f.MaxRows is { } maxR && rows.Count > maxR) return $"حداکثر {FaNum(maxR)} ردیف مجاز است.";
        var cols = (f.Components ?? []).Where(c => !FieldTypes.Computed.Contains(c.Type) && c.Type != "hidden").ToList();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i] as JsonObject;
            var rs = RowScope(f, row);
            var sc = Clone(scope);
            foreach (var (k, v) in rs) sc[k] = v?.DeepClone();
            sc["row"] = rs.DeepClone();
            foreach (var c in cols)
            {
                var cv = row?[c.Key];
                var prefix = $"ردیف {FaNum(i + 1)}: ";
                if (c.Required && (c.Type == "checkbox" ? !IsTrue(cv) : Empty(cv))) return prefix + Required(c);
                if (Empty(cv) && !HasMinItems(c)) continue;
                if (Empty(cv)) cv = new JsonArray();
                var err = CheckType(c, cv!) ?? CheckRules(c, cv!, sc);
                if (err is not null) return prefix + err;
            }
        }
        return CheckRules(f, rows, scope);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex?> Patterns = new();

    /// <summary>The designer's pattern as a JavaScript-like regex (null when it does not compile).</summary>
    public static Regex? Pattern(string pattern) => Patterns.GetOrAdd(pattern, p =>
    {
        try { return new Regex(p, RegexOptions.ECMAScript | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
        catch (ArgumentException)
        {
            try { return new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)); }
            catch (ArgumentException) { return null; }
        }
    });

    /// <summary>faNum of the web: Persian digits, «٬» thousands, at most two decimals.</summary>
    public static string FaNum(double n) =>
        PersianText.ToPersianDigits(n.ToString("#,##0.##", CultureInfo.InvariantCulture)).Replace(",", "٬").Replace(".", "٫");

    public static JsonObject Clone(JsonObject o) => (JsonObject)o.DeepClone();
}

/// <summary>
/// Cleans incoming values per field type before validation (digits to Latin, Jalali dates to ISO, numbers from
/// text, Arabic letters to Persian …). Values the browser produces pass unchanged; imports and API callers get the
/// same normal forms. Values that cannot be read are left as they are so validation reports them.
/// </summary>
public static class ValueNormalizer
{
    public static JsonNode? Normalize(FieldDef f, JsonNode? v)
    {
        if (v is null || v is JsonValue nv && nv.GetValueKind() == JsonValueKind.Null) return null;
        if (v is JsonValue sv && sv.GetValueKind() == JsonValueKind.String && sv.GetValue<string>().Trim().Length == 0 && f.Type != "hidden") return null;
        switch (f.Type)
        {
            case "text":
                return Text(v) is { } t ? JsonValue.Create(PersianText.Clean(t)) : v.DeepClone();
            case "textarea" or "richtext":
                return Text(v) is { } ta ? JsonValue.Create(Letters(ta).Trim()) : v.DeepClone();
            case "email":
                return Text(v) is { } em ? JsonValue.Create(PersianText.ToLatinDigits(em).Trim().ToLowerInvariant()) : v.DeepClone();
            case "phone":
                return Text(v) is { } ph ? JsonValue.Create(PersianText.ToLatinDigits(ph).Trim()) : v.DeepClone();
            case "mobile":
            {
                if (Text(v) is not { } mo) return v.DeepClone();
                var d = PersianText.ToLatinDigits(mo).Replace(" ", "").Replace("-", "").Trim();
                if (IranValidators.Mobile(d))
                {
                    if (d.StartsWith("+98", StringComparison.Ordinal)) d = "0" + d[3..];
                    else if (d.StartsWith("0098", StringComparison.Ordinal)) d = "0" + d[4..];
                    else if (d.StartsWith("98", StringComparison.Ordinal) && d.Length == 12) d = "0" + d[2..];
                    else if (d.StartsWith('9') && d.Length == 10) d = "0" + d;
                }
                return JsonValue.Create(d);
            }
            case "nationalCode":
            {
                if (Text(v) is not { } nc) return v.DeepClone();
                var d = Digits(nc);
                if (d.Length is 8 or 9 && d.All(char.IsAsciiDigit) && IranValidators.NationalCode(d)) d = d.PadLeft(10, '0');
                return JsonValue.Create(d);
            }
            case "legalId" or "card" or "postalCode":
                return Text(v) is { } id ? JsonValue.Create(Digits(id)) : v.DeepClone();
            case "sheba":
            {
                if (Text(v) is not { } sh) return v.DeepClone();
                var d = Digits(sh).ToUpperInvariant();
                if (d.Length == 24 && d.All(char.IsAsciiDigit)) d = "IR" + d;
                return JsonValue.Create(d);
            }
            case "number" or "currency" or "percent" or "rating" or "slider":
            {
                double? n = v is JsonValue jn && jn.GetValueKind() == JsonValueKind.Number ? J.Double(jn) : Text(v) is { } ns ? ParseNumber(ns) : null;
                if (n is null) return v.DeepClone();
                if (f.Decimals is { } dec && dec >= 0 && dec <= 10) n = Math.Round(n.Value, dec, MidpointRounding.AwayFromZero);
                return Number(n.Value);
            }
            case "date":
            {
                if (Text(v) is not { } ds) return v.DeepClone();
                var s = PersianText.ToLatinDigits(ds).Trim();
                if (JalaliYear(s) && Jalali.TryParse(s, out var j))
                    return JsonValue.Create(Jalali.ToTehran(j).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                if (FormValidator.IsIsoDate(s)) return JsonValue.Create(s);
                // a time is the Tehran day it falls on: its own day when it names no zone (Tehran's wall clock)
                if (FormValidator.IsIsoDateTime(s) && TehranClock.TryParseInstant(s, out var at))
                    return JsonValue.Create(Jalali.ToTehran(at).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                return JsonValue.Create(s);
            }
            case "datetime":
            {
                if (Text(v) is not { } ds) return v.DeepClone();
                var s = PersianText.ToLatinDigits(ds).Trim();
                if (JalaliYear(s) && Jalali.TryParse(s, out var j))
                    return JsonValue.Create(j.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                // a date alone is its Tehran midnight, a time without a zone Tehran's wall clock — "2026-03-21" and
                // "2026-03-21T00:00" are one instant — and one with "Z" or an offset the instant it names
                if ((FormValidator.IsIsoDate(s) || FormValidator.IsIsoDateTime(s)) && TehranClock.TryParseInstant(s, out var at))
                    return JsonValue.Create(at.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture));
                return JsonValue.Create(s);
            }
            case "time":
            {
                if (Text(v) is not { } ts) return v.DeepClone();
                var s = PersianText.ToLatinDigits(ts).Trim();
                if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var tm) && tm >= TimeSpan.Zero && tm < TimeSpan.FromDays(1) && s.Contains(':'))
                    return JsonValue.Create(tm.ToString(@"hh\:mm", CultureInfo.InvariantCulture));
                return JsonValue.Create(s);
            }
            case "select" or "radio":
                return v is JsonValue ? JsonValue.Create(J.Text(v) ?? v.ToJsonString()) : v.DeepClone();
            case "multiselect" or "checkboxes":
                if (v is JsonArray items) return new JsonArray(items.Where(x => x is JsonValue).Select(x => (JsonNode?)JsonValue.Create(J.Text(x) ?? "")).ToArray());
                if (v is JsonValue) return new JsonArray(JsonValue.Create(J.Text(v) ?? ""));
                return v.DeepClone();
            case "checkbox" or "switch":
                return Bool(v) is { } b ? JsonValue.Create(b) : v.DeepClone();
            case "user" or "group" or "orgUnit":
                return Principal(v, f.Type) ?? v.DeepClone();
            case "users":
                if (v is JsonArray us) return new JsonArray(us.Select(x => (JsonNode?)(Principal(x, "user") ?? x?.DeepClone())).ToArray());
                return Principal(v, "user") is { } one ? new JsonArray(one) : v.DeepClone();
            case "file" or "image" or "signature":
                return FileRef(v) ?? v.DeepClone();
            case "files":
                if (v is JsonArray fs) return new JsonArray(fs.Select(x => (JsonNode?)(FileRef(x) ?? x?.DeepClone())).ToArray());
                return FileRef(v) is { } fr ? new JsonArray(fr) : v.DeepClone();
            case "lookup":
                if (f.Multiple)
                {
                    // each chosen record once; nulls and blanks are no record
                    if (v is JsonArray refs)
                        return new JsonArray(refs.Where(x => !FormValidator.Empty(x)).Select(x => LookupRef(x) ?? x!.DeepClone())
                            .GroupBy(x => x is JsonObject o ? J.Text(o["value"]) ?? "" : x.ToJsonString()).Select(g => (JsonNode?)g.First()).ToArray());
                    return LookupRef(v) is { } single ? new JsonArray(single) : v.DeepClone();
                }
                return LookupRef(v) ?? v.DeepClone();
            case "grid":
            {
                if (v is not JsonArray rows) return v.DeepClone();
                var outRows = new JsonArray();
                foreach (var row in rows)
                {
                    if (row is not JsonObject ro) { outRows.Add(row?.DeepClone()); continue; }
                    var r = new JsonObject();
                    foreach (var c in f.Components ?? [])
                        if (ro.TryGetPropertyValue(c.Key, out var cv) && !FieldTypes.Computed.Contains(c.Type)) r[c.Key] = Normalize(c, cv);
                    outRows.Add(r);
                }
                return outRows;
            }
            default:
                return v.DeepClone();
        }
    }

    public static JsonNode Number(double n) =>
        n == Math.Floor(n) && Math.Abs(n) < 9e15 ? JsonValue.Create((long)n) : JsonValue.Create(n);

    public static double? ParseNumber(string s)
    {
        s = PersianText.ToLatinDigits(s).Replace(",", "").Replace("٬", "").Replace("٫", ".").Replace(" ", "").Trim();
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) ? d : null;
    }

    public static bool? Bool(JsonNode? v)
    {
        if (v is not JsonValue x) return null;
        switch (x.GetValueKind())
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Number: return J.Double(x) != 0;
            case JsonValueKind.String:
                var s = PersianText.Normalize(x.GetValue<string>()).Trim();
                if (s is "true" or "1" or "بله" or "اری" or "yes" or "y" or "✓" or "دارد" or "فعال") return true;
                if (s is "false" or "0" or "خیر" or "نه" or "no" or "n" or "ندارد" or "غیرفعال") return false;
                return null;
            default: return null;
        }
    }

    private static string? Text(JsonNode? v) => v is JsonValue x && x.GetValueKind() is JsonValueKind.String or JsonValueKind.Number ? J.Text(v) : null;

    /// <summary>Starts with a Jalali year (1200–1600): «1405/09/10», «1405-09-10 14:30».</summary>
    private static bool JalaliYear(string s) => s.Length >= 8 && int.TryParse(s[..4], out var y) && y is >= 1200 and <= 1600;

    private static string Letters(string s) => s.Replace('ي', 'ی').Replace('ى', 'ی').Replace('ك', 'ک');

    private static string Digits(string s) => PersianText.ToLatinDigits(s).Replace(" ", "").Replace("-", "").Trim();

    private static JsonObject? Principal(JsonNode? v, string fieldType)
    {
        var type = fieldType switch { "group" => "group", "orgUnit" => "org_unit", _ => "user" };
        if (v is JsonObject o && Guid.TryParse(J.Str(o, "id"), out var id)) return new JsonObject { ["type"] = type, ["id"] = id.ToString(), ["name"] = J.Str(o, "name") };
        if (v is JsonValue && Guid.TryParse(J.Text(v), out var id2)) return new JsonObject { ["type"] = type, ["id"] = id2.ToString(), ["name"] = null };
        return null;
    }

    /// <summary>A lookup's record as stored: its value, label and id (the server takes the label and id, and the columns
    /// expressions read, from the source; what the browser sends besides the value is not kept).</summary>
    private static JsonObject? LookupRef(JsonNode? v) => v switch
    {
        JsonObject lo => new JsonObject { ["value"] = J.Text(lo["value"]) ?? J.Text(lo["id"]), ["label"] = J.Str(lo, "label"), ["recordId"] = J.Str(lo, "recordId") },
        JsonValue => new JsonObject { ["value"] = J.Text(v), ["label"] = null, ["recordId"] = null },
        _ => null,
    };

    private static JsonObject? FileRef(JsonNode? v)
    {
        if (v is JsonObject o && Guid.TryParse(J.Str(o, "id"), out var id)) return new JsonObject { ["id"] = id.ToString(), ["name"] = J.Str(o, "name") };
        if (v is JsonValue && Guid.TryParse(J.Text(v), out var id2)) return new JsonObject { ["id"] = id2.ToString(), ["name"] = null };
        return null;
    }
}
