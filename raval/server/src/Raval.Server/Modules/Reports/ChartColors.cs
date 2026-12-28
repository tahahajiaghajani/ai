using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.Modules.Reports;

/// <summary>
/// The colours a report's visual may give what its chart draws: tokens, never a typed colour — the chart palette's eight hues
/// in their fixed order (the slots series take when the visual names none) and five that carry a meaning: success, warning and
/// error (the goals' status colours), info (a calm blue) and neutral (a grey, darker than «سایر»'s). Each has its step for a
/// light surface (the screen and paper) and one for a dark one, chosen from the same ramps. The web's
/// <c>charts/colors.ts</c> has the same table; both read server/tests/Raval.Tests/Reports/chart-colors.json.
/// </summary>
public static class ChartPalette
{
    /// <summary>A token and its colour on a light surface and on a dark one.</summary>
    public sealed record Token(string Name, string Light, string Dark);

    public static readonly IReadOnlyList<Token> Tokens =
    [
        new("blue", "#257de0", "#338ced"),
        new("orange", "#f47230", "#e76624"),
        new("teal", "#00b894", "#00a888"),
        new("yellow", "#f2a600", "#d28e05"),
        new("pink", "#ee7fac", "#e24d8b"),
        new("green", "#008a17", "#0aac23"),
        new("violet", "#6a4ce2", "#9887ef"),
        new("red", "#ec4647", "#eb6263"),
        new("success", "#0aac23", "#0aac23"),
        new("warning", "#fbb315", "#fbb315"),
        new("error", "#dc3c3d", "#dc3c3d"),
        new("info", "#1b64be", "#338ced"),
        new("neutral", "#8c8c8c", "#8c8c8c"),
    ];

    /// <summary>The palette's hues: the first tokens, the series' slots in their order.</summary>
    public const int Hues = 8;

    /// <summary>Text inside a fill: white, or the charts' ink.</summary>
    public const string White = "#ffffff", Ink = "#1f2937";

    private static readonly Dictionary<string, Token> ByName = Tokens.ToDictionary(t => t.Name, StringComparer.Ordinal);

    public static bool Known(string? name) => name is not null && ByName.ContainsKey(name);

    /// <summary>A token's colour (<c>#rrggbb</c>) on a light surface, or on a dark one; none for what is no token.</summary>
    public static string? Hex(string? name, bool dark = false) =>
        name is not null && ByName.TryGetValue(name, out var t) ? dark ? t.Dark : t.Light : null;

    /// <summary>The text that reads on a fill of that colour: white or the ink, whichever stands out more from it (WCAG
    /// contrast) — the ink on yellow, amber, teal, pink, the status green and grey.</summary>
    public static string TextOn(string hex) => Contrast(hex, White) >= Contrast(hex, Ink) ? White : Ink;

    private static double Luminance(string hex)
    {
        double Channel(int at)
        {
            var c = int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(1) + 0.7152 * Channel(3) + 0.0722 * Channel(5);
    }

    private static double Contrast(string a, string b)
    {
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }
}

/// <summary>
/// The colours one visual gives (as <see cref="Visuals.Clean"/> keeps them): a measure's series by its column (<c>colors</c>:
/// m0 …) and a grouping's value — a series of a second grouping, a bar of a single series, a slice, a stage — by the value
/// itself (<c>categoryColors</c>, keyed by <see cref="Key"/>). What has none takes its default; «سایر» and the previous
/// period stay grey.
/// </summary>
public sealed class ChartColors
{
    public static readonly ChartColors None = new(null, null);

    private readonly JsonObject? measures, values;

    private ChartColors(JsonObject? measures, JsonObject? values) => (this.measures, this.values) = (measures, values);

    public static ChartColors Of(JsonObject? visual) =>
        visual is null || (visual["colors"] is not JsonObject && visual["categoryColors"] is not JsonObject)
            ? None
            : new(visual["colors"] as JsonObject, visual["categoryColors"] as JsonObject);

    /// <summary>The colour of a measure's series, on paper or a light screen.</summary>
    public string? Measure(string column) => ChartPalette.Hex(measures.Str(column));

    /// <summary>The colour of a grouping's value (its raw value, not its label).</summary>
    public string? Value(JsonNode? raw) => Key(raw) is { } key ? ChartPalette.Hex(values.Str(key)) : null;

    /// <summary>A grouping's value as <c>categoryColors</c> names it (web: <c>valueKey</c>): text as it is, a number as JavaScript
    /// writes it («4», «4.5», «1e-7»), yes or no as «true» or «false», none as the empty text; a list or an object (no grouping
    /// gives one) as nothing.</summary>
    public static string? Key(JsonNode? raw)
    {
        if (raw is null) return "";
        if (raw is not JsonValue v) return null;
        return v.GetValueKind() switch
        {
            JsonValueKind.String => v.TryGetValue<string>(out var text) ? text : JsonSerializer.Deserialize<string>(v.ToJsonString()),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            // as the browser reads it: the number its JSON text names (a decimal's «4.50» is 4.5)
            JsonValueKind.Number => Number(double.Parse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture)),
            JsonValueKind.Null => "",
            _ => null,
        };
    }

    /// <summary>A number as JavaScript's <c>String(n)</c> writes it: its shortest digits, plainly from 1e-6 up to 1e21, else
    /// with an exponent.</summary>
    public static string Number(double d)
    {
        if (double.IsNaN(d)) return "NaN";
        if (double.IsInfinity(d)) return d > 0 ? "Infinity" : "-Infinity";
        if (d == 0) return "0";
        // the shortest digits that read back as the number, and where its point is
        var r = Math.Abs(d).ToString("R", CultureInfo.InvariantCulture);
        var e = r.IndexOf('E');
        var exp = e < 0 ? 0 : int.Parse(r[(e + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        var mantissa = e < 0 ? r : r[..e];
        var dot = mantissa.IndexOf('.');
        var digits = mantissa.Replace(".", "");
        var n = (dot < 0 ? mantissa.Length : dot) + exp;
        var lead = digits.Length - digits.TrimStart('0').Length;
        digits = digits.Trim('0');
        n -= lead;
        var k = digits.Length;
        var sign = d < 0 ? "-" : "";
        if (k <= n && n <= 21) return sign + digits + new string('0', n - k);
        if (0 < n && n <= 21) return sign + digits[..n] + "." + digits[n..];
        if (-6 < n && n <= 0) return sign + "0." + new string('0', -n) + digits;
        var power = (n - 1 < 0 ? "-" : "+") + Math.Abs(n - 1).ToString(CultureInfo.InvariantCulture);
        return sign + (k == 1 ? digits : digits[..1] + "." + digits[1..]) + "e" + power;
    }
}
