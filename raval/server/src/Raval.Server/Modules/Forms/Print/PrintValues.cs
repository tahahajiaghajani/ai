using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Print;

/// <summary>
/// What a print shows of a record, for its renderer (<see cref="RecordPdf"/>): which fields the reader sees, their values as
/// people read them (masked where the reader may not see them), a grid's rows, the pictures of image fields and the
/// record's own values (<c>$number</c> …). <see cref="RecordValues"/> is a record as one person may read it,
/// <see cref="SampleValues"/> a template's preview (labels in place of values: no record, no data).
/// </summary>
public interface IPrintValues
{
    ParsedSchema Schema { get; }
    /// <summary>The field is shown to the reader: not hidden for them, its own condition and its containers' hold.</summary>
    bool Visible(FieldEntry entry);
    /// <summary>The field's value as text ("" when empty).</summary>
    string Text(FieldDef field);
    /// <summary>A grid's rows.</summary>
    IReadOnlyList<JsonObject> Rows(FieldDef grid);
    /// <summary>A cell of a grid's row as text.</summary>
    string Cell(FieldDef column, JsonObject row);
    /// <summary>The picture of an image or signature field (null: none, unreadable or masked — its text is shown instead).</summary>
    PdfImage? Image(FieldDef field);
    /// <summary>A value of the record or of the print (<see cref="PrintLayout.SystemKeys"/>), "" for any other key.</summary>
    string Builtin(string key);
}

/// <summary>Values as a print shows them: <see cref="ValueText.Shown"/> (Persian digits, Jalali dates, option labels, names),
/// masked values as they are, rich text as its text.</summary>
public static partial class PrintText
{
    /// <summary>Types whose values read left to right (codes, numbers people type, addresses).</summary>
    public static readonly HashSet<string> LeftToRight = ["nationalCode", "legalId", "sheba", "card", "postalCode", "mobile", "phone", "email"];

    public static string Value(FieldDef f, JsonNode? v, bool masked)
    {
        if (masked) return v is JsonValue ? J.Text(v) ?? RecordSecurity.MaskAll : RecordSecurity.MaskAll;
        if (v is null || FormValidator.Empty(v)) return "";
        switch (f.Type)
        {
            case "grid":
                return v is JsonArray rows ? $"{Fa(rows.Count)} ردیف" : "";
            case "richtext":
                return Html(J.Text(v));
            case "time":
                return PersianText.ToPersianDigits(J.Text(v) ?? "");
            case "calc" when v is JsonValue n && n.GetValueKind() == JsonValueKind.Number && J.Num(v) is { } number:
                return ValueText.FaNum(number, f.Decimals);
            default:
                return ValueText.Shown(f, v);
        }
    }

    public static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    [GeneratedRegex(@"<\s*(br|/p|/div|/li|/h[1-6]|/tr)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Breaks();
    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex Tags();
    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex Spaces();

    /// <summary>The text of rich text (its paragraphs and line breaks as lines, the tags dropped).</summary>
    public static string Html(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = WebUtility.HtmlDecode(Tags().Replace(Breaks().Replace(html, "\n"), ""));
        var lines = text.Replace("\r", "").Split('\n').Select(l => Spaces().Replace(l, " ").Trim());
        return string.Join("\n", lines).Trim('\n');
    }
}

/// <summary>
/// A record as one reader may read it: the data <see cref="RecordSecurity.ForReader"/> gave them (fields hidden for them
/// removed, sensitive values masked without «دیدن داده‌های حساس»), which fields they see (<see cref="FormValidator.Mode"/>
/// over that data and their field access) and the pictures of its image fields read beforehand. It notes the fields whose
/// values went into the file (<see cref="Shown"/>), kept with the print for who may download it.
/// </summary>
public sealed class RecordValues(ParsedSchema schema, JsonObject data, IReadOnlyCollection<string> masked, IReadOnlyDictionary<string, string> states,
    FormValidator validator, IReadOnlyDictionary<Guid, PdfImage> images, Func<string, string> builtin) : IPrintValues
{
    private readonly JsonObject _scope = FormValidator.Scope(schema, data);
    private readonly HashSet<string> _masked = new(masked, StringComparer.Ordinal);

    public ParsedSchema Schema => schema;
    public HashSet<string> Shown { get; } = new(StringComparer.Ordinal);

    public bool Visible(FieldEntry entry) => validator.Mode(entry, _scope, states).Visible;

    public string Text(FieldDef field)
    {
        Shown.Add(field.Key);
        return PrintText.Value(field, data[field.Key], field.Type != "grid" && _masked.Contains(field.Key));
    }

    public IReadOnlyList<JsonObject> Rows(FieldDef grid)
    {
        Shown.Add(grid.Key);
        return data[grid.Key] is JsonArray rows ? rows.OfType<JsonObject>().ToList() : [];
    }

    public string Cell(FieldDef column, JsonObject row) =>
        column.Type == "hidden" ? "" : PrintText.Value(column, row[column.Key], RecordSecurity.LooksMasked(row[column.Key]));

    public PdfImage? Image(FieldDef field)
    {
        if (_masked.Contains(field.Key) || data[field.Key] is not JsonObject file) return null;
        Shown.Add(field.Key);
        return Guid.TryParse(J.Str(file, "id"), out var id) ? images.GetValueOrDefault(id) : null;
    }

    public string Builtin(string key) => builtin(key);
}

/// <summary>A template's preview: every field shown, each value its label in «‹›», two rows in each grid, no pictures.</summary>
public sealed class SampleValues(ParsedSchema schema, Func<string, string> builtin) : IPrintValues
{
    private static readonly IReadOnlyList<JsonObject> TwoRows = [new JsonObject(), new JsonObject()];

    public ParsedSchema Schema => schema;
    public bool Visible(FieldEntry entry) => entry.Field.Type != "hidden";
    public string Text(FieldDef field) => field.Type == "grid" ? $"{PrintText.Fa(2)} ردیف" : $"‹{field.Label}›";
    public IReadOnlyList<JsonObject> Rows(FieldDef grid) => TwoRows;
    public string Cell(FieldDef column, JsonObject row) => column.Type == "hidden" ? "" : $"‹{column.Label}›";
    public PdfImage? Image(FieldDef field) => null;
    public string Builtin(string key) => builtin(key);
}
