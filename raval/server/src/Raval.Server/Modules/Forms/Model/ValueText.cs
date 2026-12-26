using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Model;

/// <summary>Values as text for people: titles, search text, Excel cells and history (Jalali dates, option labels, names).</summary>
public static class ValueText
{
    public static string Display(FieldDef f, JsonNode? v)
    {
        if (v is null || FormValidator.Empty(v)) return "";
        switch (f.Type)
        {
            case "select" or "radio":
                return f.OptionLabel(J.Text(v)) ?? "";
            case "multiselect" or "checkboxes":
                return v is JsonArray a ? string.Join("، ", a.Select(x => f.OptionLabel(J.Text(x)) ?? "")) : J.Text(v) ?? "";
            case "checkbox" or "switch":
                return ValueNormalizer.Bool(v) switch { true => "بله", false => "خیر", _ => J.Text(v) ?? "" };
            case "date":
                return J.Text(v) is { } d && DateTime.TryParseExact(d, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    ? Jalali.Format(Jalali.FromTehran(day)) : J.Text(v) ?? "";
            case "datetime":
                return J.Text(v) is { } dt && TehranClock.TryParseInstant(dt, out var at) ? Jalali.Format(at, withTime: true) : J.Text(v) ?? "";
            case "user" or "group" or "orgUnit" or "file" or "image" or "signature":
                return v is JsonObject o ? J.Str(o, "name") ?? "" : J.Text(v) ?? "";
            case "users" or "files":
                return v is JsonArray arr ? string.Join("، ", arr.Select(x => x is JsonObject xo ? J.Str(xo, "name") ?? "" : J.Text(x) ?? "")) : "";
            case "lookup":
                if (v is JsonArray refs) return string.Join("، ", refs.Select(x => x is JsonObject xo ? J.Str(xo, "label") ?? J.Text(xo["value"]) ?? "" : J.Text(x) ?? ""));
                return v is JsonObject lo ? J.Str(lo, "label") ?? J.Text(lo["value"]) ?? "" : J.Text(v) ?? "";
            case "grid":
                return v is JsonArray rows ? $"{rows.Count} ردیف" : "";
            case "number" or "currency" or "percent" or "rating" or "slider":
                return J.Num(v) is { } n ? n.ToString("0.##########", CultureInfo.InvariantCulture) : J.Text(v) ?? "";
            default:
                return v switch
                {
                    JsonValue => J.Text(v) ?? "",
                    JsonObject o2 => J.Str(o2, "label") ?? J.Str(o2, "name") ?? o2.ToJsonString(),
                    _ => v.ToJsonString(),
                };
        }
    }

    /// <summary>
    /// How the database reads the text <see cref="Display"/> makes of a value of <paramref name="f"/>, for the header
    /// search's excerpts (<c>forms.excerpt_grid</c> and <c>forms.excerpt_list</c>, migration 0196: what it sends of a value
    /// and how long its text is, never counted longer than this text): "option" (a choice's label, by its value),
    /// "options" (several), "flag" («بله»/«خیر»), "date", "datetime", "number", "name" (a person, a group, a unit or a file
    /// by its name), "names" (a list of them), "lookup", "grid", else "text" (the value as it is). A change to
    /// <see cref="Display"/> is a change to this and to those functions.
    /// </summary>
    public static string TextKind(FieldDef f) => f.Type switch
    {
        "select" or "radio" => "option",
        "multiselect" or "checkboxes" => "options",
        "checkbox" or "switch" => "flag",
        "date" => "date",
        "datetime" => "datetime",
        "number" or "currency" or "percent" or "rating" or "slider" => "number",
        "user" or "group" or "orgUnit" or "file" or "image" or "signature" => "name",
        "users" or "files" => "names",
        "lookup" => "lookup",
        "grid" => "grid",
        _ => "text",
    };

    /// <summary>
    /// A value as people read it in a title (twin of the web's formatValue): Persian digits with «٬» thousands, «ریال» for
    /// amounts, «٪» for percentages, Jalali dates in Persian digits. <see cref="Display"/> stays plain for search, Excel
    /// and history.
    /// </summary>
    public static string Shown(FieldDef f, JsonNode? v)
    {
        if (v is null || FormValidator.Empty(v)) return "";
        switch (f.Type)
        {
            case "number" or "rating" or "slider" when J.Num(v) is { } n: return FaNum(n, f.Decimals);
            case "currency" when J.Num(v) is { } amount: return FaNum(amount, null) + " ریال";
            case "percent" when J.Num(v) is { } p: return FaNum(p, f.Decimals) + "٪";
            case "date" or "datetime": return PersianText.ToPersianDigits(Display(f, v));
            default: return Display(f, v);
        }
    }

    /// <summary>faNum of the web: at most <paramref name="decimals"/> (default two) decimals, at least that many when given.</summary>
    public static string FaNum(double n, int? decimals)
    {
        var max = Math.Clamp(decimals ?? 2, 0, 10);
        var min = decimals is null ? 0 : max;
        var format = "#,##0" + (max > 0 ? "." + new string('0', min) + new string('#', max - min) : "");
        return PersianText.ToPersianDigits(n.ToString(format, CultureInfo.InvariantCulture)).Replace(",", "٬").Replace(".", "٫");
    }

    /// <summary>Text of a grid for search and history: the values of each row, of the columns <see cref="GridColumns"/>
    /// reads. At most <paramref name="max"/> characters: the rows after them are not read.</summary>
    public static string GridText(FieldDef grid, JsonNode? v, FieldDef? current = null, int max = int.MaxValue)
    {
        if (v is not JsonArray rows) return "";
        var columns = GridColumns(grid, current).ToList();
        var sb = new StringBuilder();
        foreach (var row in rows.OfType<JsonObject>())
        {
            foreach (var c in columns)
                if (Display(c, row[c.Key]) is { Length: > 0 } t) sb.Append(t).Append(' ');
            if (sb.Length >= max) return sb.ToString(0, max);
        }
        return sb.ToString();
    }

    /// <summary>The columns of a grid its text reads (<see cref="GridText"/>), in their order: none sensitive in this grid or
    /// in its <paramref name="current"/> definition.</summary>
    public static IEnumerable<FieldDef> GridColumns(FieldDef grid, FieldDef? current = null)
    {
        var secret = (current?.Components ?? []).Where(c => c.Sensitive).Select(c => c.Key).ToHashSet(StringComparer.Ordinal);
        return (grid.Components ?? []).Where(c => !c.Sensitive && !secret.Contains(c.Key));
    }

    private static readonly Regex Template = new(@"\{\{\s*([A-Za-z$][A-Za-z0-9_]*)\s*\}\}", RegexOptions.Compiled);

    /// <summary>The field's definition when it is sensitive in the record's version or in <paramref name="current"/>.</summary>
    private static FieldDef? SensitiveDef(FieldDef f, ParsedSchema? current) =>
        f.Sensitive ? f : current?.Field(f.Key) is { Sensitive: true } cf ? cf : null;

    /// <summary>Hidden from some people in the record's version or in <paramref name="current"/>.</summary>
    private static bool HiddenForSome(FieldDef f, ParsedSchema? current) =>
        f.Access?.HiddenFor.Count > 0 || current?.Field(f.Key)?.Access?.HiddenFor.Count > 0;

    /// <summary>"{{fullName}} — {{amount}}": sensitive fields masked, system values $number/$status. A record of an older
    /// version also follows <paramref name="current"/> (a field made sensitive or hidden later is so in its title).</summary>
    public static string? Title(string? template, ParsedSchema schema, JsonObject data, string? number, ParsedSchema? current = null)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var s = Template.Replace(template, m =>
        {
            var key = m.Groups[1].Value;
            if (key == "$number") return number ?? "";
            var f = schema.Field(key);
            if (f is null || HiddenForSome(f, current)) return "";
            if (SensitiveDef(f, current) is { } sf) return FormValidator.Empty(data[key]) ? "" : J.Text(Services.RecordSecurity.Mask(sf, data[key])) ?? "";
            return Shown(f, data[key]);
        }).Trim();
        s = Regex.Replace(s, @"\s{2,}", " ");
        return s.Length == 0 ? null : s.Length > 300 ? s[..300] : s;
    }

    /// <summary>Text indexed for full-text search: number, title and every non-sensitive value (by the record's version
    /// and by <paramref name="current"/>): <see cref="SearchParts"/>.</summary>
    public static string Search(ParsedSchema schema, JsonObject data, string? number, string? title, ParsedSchema? current = null)
    {
        var sb = new StringBuilder();
        if (number is not null) sb.Append(number).Append(' ');
        if (title is not null) sb.Append(title).Append(' ');
        string? last = null;
        foreach (var (f, t) in SearchParts(schema, data, current))
        {
            // the parts of one field are written together: the text ends after a whole field
            if (last is not null && last != f.Key && sb.Length > 100_000) break;
            sb.Append(t).Append(' ');
            last = f.Key;
        }
        return sb.ToString();
    }

    /// <summary>
    /// The values of a record its search text holds, field by field in the order of the schema: a field's text
    /// (<see cref="Display"/>, a grid's <see cref="GridText"/>) and, for a select or radio, its stored value too. Sensitive
    /// values and fields hidden from some people — by the record's version or by <paramref name="current"/> — are not
    /// searchable (search would reveal them), nor are hidden fields: the header search's excerpts read the same, a grid's
    /// text made only as far as <paramref name="max"/> characters.
    /// </summary>
    public static IEnumerable<(FieldDef Field, string Text)> SearchParts(ParsedSchema schema, JsonObject data, ParsedSchema? current = null, int max = int.MaxValue)
    {
        foreach (var f in SearchFields(schema, current))
        {
            var t = f.Type == "grid" ? GridText(f, data[f.Key], current?.Field(f.Key), max) : Display(f, data[f.Key]);
            if (t.Length > 0) yield return (f, t);
            if (f.Type is "select" or "radio" && J.Text(data[f.Key]) is { } raw) yield return (f, raw);
        }
    }

    /// <summary>The fields whose values a record's search text holds (<see cref="SearchParts"/>), in the order of the schema:
    /// none sensitive, of type hidden or hidden from some people, by the record's version or by <paramref name="current"/>
    /// (of a grid, the columns <see cref="GridColumns"/> reads). What the header search's excerpts read of a record, and
    /// all the database sends them.</summary>
    public static IEnumerable<FieldDef> SearchFields(ParsedSchema schema, ParsedSchema? current = null) =>
        schema.Fields.Where(f => SensitiveDef(f, current) is null && f.Type is not "hidden" && !HiddenForSome(f, current));
}
