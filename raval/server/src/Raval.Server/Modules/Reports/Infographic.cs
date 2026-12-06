using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>A number as an infographic shows it: what it is of and its text («—» when the result has none).</summary>
public sealed record FigureValue(string Label, string Text);

/// <summary>«عدد با نماد»: a big number with its label, and its change against the compared period when the report compares.</summary>
public sealed record StatFigure(string Label, string Text, string? Change);

/// <summary>«نمادنگار»: <see cref="Filled"/> icons of <see cref="Of"/> coloured for a share; «—» and none coloured when the
/// result has no number for it.</summary>
public sealed record PictogramFigure(int Filled, int Of, string Share, string Caption);

/// <summary>«مقایسهٔ دوتایی»: two numbers side by side and, when both are there, how the first stands to the second.</summary>
public sealed record CompareFigure(FigureValue A, FigureValue B, string? Sentence);

/// <summary>A page an infographic is laid out on, in millimetres.</summary>
public sealed record Canvas(string Name, string Label, double Width, double Height);

/// <summary>
/// An infographic's number widgets and the fixed page it may be laid out on. Four widgets show numbers of a saved report:
/// <c>stat</c> («عدد با نماد»: a big number with an icon), <c>pictogram</c> («نمادنگار»: N icons, a group's share of them
/// coloured), <c>compare</c> («مقایسهٔ دوتایی»: two groups, or this period and the compared one) and <c>callout</c> («متن با
/// عدد»: a sentence whose numbers are placeholders). Each reads its report's result as the one who sees it gets it — the
/// dashboard's run for its viewer, a scheduled delivery for each recipient, so their scope and masks — and never shows a
/// number typed by hand: a callout's text holds no digits outside its placeholders (<see cref="Problem"/>), which are filled
/// from the result (<see cref="Fill"/>; a group the result has not, a period it does not compare: «—»), and every other text
/// typed on an infographic holds none but a year (<see cref="TypedProblem"/>, <see cref="CheckTyped"/>).
/// <para>The web (modules/reports/infographic.ts) draws them by the same rules, and both read
/// tests/Reports/infographic-cases.json. A server-drawn page (PDF) takes its size from <see cref="CanvasOf"/> and its numbers
/// from <see cref="StatOf"/>, <see cref="PictogramOf"/>, <see cref="CompareOf"/> and <see cref="Fill"/>.</para>
/// </summary>
public static partial class Infographic
{
    public static readonly IReadOnlyList<string> Types = ["stat", "pictogram", "compare", "callout"];

    /// <summary>The icons a stat or a pictogram may take (the web draws each with one of its bundled icons).</summary>
    public static readonly IReadOnlyList<string> Icons =
    [
        "user", "team", "man", "woman", "file", "done", "home", "bank", "shop", "car", "truck", "medicine", "heart",
        "money", "wallet", "card", "check", "close", "clock", "calendar", "bolt", "trophy", "star", "flag", "location",
        "phone", "mail", "tool", "shield", "book", "rocket", "smile", "alert", "gift",
    ];

    /// <summary>How many icons a pictogram draws.</summary>
    public static readonly IReadOnlyList<int> IconCounts = [10, 20, 50, 100];

    public const int MaxText = 1000;

    /// <summary>A callout's placeholders, and whether each takes a group (<c>{value:تهران}</c>).</summary>
    public static readonly IReadOnlyList<(string Name, bool Grouped)> Placeholders =
    [
        ("value", true), ("total", false), ("share", true), ("prev", true), ("change", true), ("period", false),
        ("prevPeriod", false), ("count", false), ("top", false), ("top.value", false), ("bottom", false), ("bottom.value", false),
    ];

    public static readonly IReadOnlyList<Canvas> Canvases =
    [
        new("a4-portrait", "A4 ایستاده", 210, 297),
        new("a4-landscape", "A4 خوابیده", 297, 210),
        new("wide", "۱۶:۹ (ارائه)", 338.67, 190.5),
    ];

    public const string Missing = "—";

    public static bool Is(string? type) => type is not null && Types.Contains(type);

    // ------------------------------------------------------------------------------------------ storing
    /// <summary>A number widget's own fields as stored, from those sent: the measure (its key, else the report's first), the
    /// group it reads (else the total), a pair's second group (else the compared period), a stat's or pictogram's icon (one of
    /// <see cref="Icons"/>, else its own), a pictogram's count of icons and a callout's text — refused with the reason when it
    /// has a problem.</summary>
    public static void Clean(JsonObject from, JsonObject to, string type)
    {
        if (from.Str("measure") is { } m && MeasureKey().IsMatch(m)) to["measure"] = m;
        if (Group(from.Str("row")) is { } row) to["row"] = row;
        if (type == "compare" && Group(from.Str("other")) is { } other) to["other"] = other;
        if (type is "stat" or "pictogram")
            to["icon"] = from.Str("icon") is { } icon && Icons.Contains(icon) ? icon : type == "stat" ? "file" : "user";
        if (type == "pictogram") to["icons"] = Int(from["icons"]) is { } n && IconCounts.Contains(n) ? n : 10;
        if (type == "callout")
        {
            var text = (from.Str("text") ?? "").Trim();
            if (Problem(text) is { } problem) throw ApiException.Validation(new Dictionary<string, string[]> { ["layout"] = [problem] });
            to["text"] = text;
        }
    }

    /// <summary>A dashboard's settings as stored: its canvas one of <see cref="Canvases"/> (any other is none: the page as wide
    /// as the screen); the rest as sent.</summary>
    public static JsonObject Settings(JsonObject? input)
    {
        var settings = input?.DeepClone() as JsonObject ?? new JsonObject();
        if (settings.ContainsKey("canvas") && CanvasOf(settings) is null) settings.Remove("canvas");
        return settings;
    }

    /// <summary>The page an infographic is laid out on, null for none.</summary>
    public static Canvas? CanvasOf(JsonObject? settings) =>
        settings.Str("canvas") is { } name ? Canvases.FirstOrDefault(c => c.Name == name) : null;

    private static string? Group(string? s)
    {
        var g = PersianText.Clean(s);
        return g.Length == 0 ? null : g.Length > 200 ? g[..200] : g;
    }

    private static int? Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    // ------------------------------------------------------------------------------------------ a callout's text
    /// <summary>What is wrong with a callout's text, null when nothing: it is needed, at most <see cref="MaxText"/> long, its
    /// placeholders are known (a group only where one is taken) and it types no number of its own.</summary>
    public static string? Problem(string? text)
    {
        text = text?.Trim() ?? "";
        if (text.Length == 0) return "متن را بنویسید؛ عددهای آن با جای‌نگهدار از نتیجهٔ گزارش می‌آیند، مانند {value}.";
        if (text.Length > MaxText) return $"متن حداکثر {Fmt.Number(MaxText, 0)} نویسه است.";
        var outside = new StringBuilder();
        var at = 0;
        foreach (Match t in Token().Matches(text))
        {
            outside.Append(text, at, t.Index - at).Append(' ');
            at = t.Index + t.Length;
            var name = t.Groups[1].Value.Trim();
            var known = Placeholders.FirstOrDefault(p => p.Name == name);
            if (known.Name is null)
                return $"جای‌نگهدار «{{{name}}}» شناخته نیست؛ این‌ها هستند: {string.Join("، ", Placeholders.Select(p => $"{{{p.Name}}}"))}.";
            if (!known.Grouped && GroupOf(t) is not null)
                return $"«{{{name}}}» گروه نمی‌گیرد؛ گروه را به {{value}}، {{share}}، {{prev}} یا {{change}} بدهید، مانند {{value:تهران}}.";
        }
        outside.Append(text, at, text.Length - at);
        return Digits().Match(outside.ToString()) is { Success: true } typed
            ? $"عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: به‌جای «{typed.Value}» جای‌نگهداری مانند {{value}} بگذارید."
            : null;
    }

    private static string? GroupOf(Match t) => t.Groups[2].Success && t.Groups[2].Value.Trim() is { Length: > 0 } g ? g : null;

    // ------------------------------------------------------------------------------------------ what is typed on it
    /// <summary>What is wrong with a text typed on an infographic (a widget's title, a stat's label, a text widget, the page's
    /// own title, subtitle and description), null when nothing: its numbers come from the reports, so it types none — but a
    /// year (۱۴۰۵, 2026: four digits from 1300 to 1499 or 1900 to 2099, standing alone; a fraction, a percentage, a grouped
    /// number or a date is no year). <paramref name="where"/> names the field in the refusal.</summary>
    public static string? TypedProblem(string? text, string where)
    {
        foreach (Match n in TypedNumber().Matches(text ?? ""))
            if (!Year().IsMatch(PersianText.ToLatinDigits(n.Value)))
                return $"عددها از نتیجهٔ گزارش می‌آیند، نه تایپ‌شده: «{n.Value}» را از {where} بردارید (سالی مانند ۱۴۰۵ می‌ماند)؛ عدد گزارش را با «متن با عدد» بیاورید.";
        return null;
    }

    /// <summary>
    /// A page as it is saved (its widgets already cleaned), refused with the first number it types (<see cref="TypedProblem"/>):
    /// a number widget's title — a stat's label, which its sentence in the Excel file and the email repeats — on any page; on an
    /// infographic, whose foot says «اعداد از داده‌های سامانه», also every other widget's title, a text widget and the page's own
    /// title, subtitle and description (its head).
    /// </summary>
    public static void CheckTyped(bool infographic, string title, string? description, JsonObject? settings, JsonArray layout)
    {
        static void Refuse(string field, string? problem)
        {
            if (problem is not null) throw ApiException.Validation(new Dictionary<string, string[]> { [field] = [problem] });
        }
        if (infographic)
        {
            Refuse("title", TypedProblem(title, "عنوان اینفوگرافیک"));
            Refuse("settings", TypedProblem(settings.Str("subtitle"), "زیرعنوان"));
            Refuse("description", TypedProblem(description, "توضیح"));
        }
        foreach (var w in layout.OfType<JsonObject>())
        {
            var type = w.Str("type");
            if (!infographic && !Is(type)) continue;
            Refuse("layout", TypedProblem(w.Str("title"), type == "stat" ? "برچسب" : "عنوان"));
            if (type == "text") Refuse("layout", TypedProblem(w.Str("text"), "متن"));
        }
    }

    /// <summary>The text with its placeholders filled from the result: <c>{value}</c> the widget's number (of its group, else
    /// the total), <c>{total}</c>, <c>{share}</c> of the total (a count or a sum), <c>{prev}</c> and <c>{change}</c> against the
    /// compared period, <c>{period}</c>, <c>{prevPeriod}</c>, <c>{count}</c> of groups, <c>{top}</c>/<c>{bottom}</c> and their
    /// <c>.value</c>; <c>{value:تهران}</c> (and share, prev, change) of another group. A placeholder it does not know stays.</summary>
    public static string Fill(string text, QueryResult r, string? measure, string? row) =>
        Token().Replace(text, t => Placeholder(r, Measure(r, measure), row, t.Groups[1].Value.Trim(), GroupOf(t)) ?? t.Value);

    private static string? Placeholder(QueryResult r, ResultColumn? m, string? row, string name, string? group)
    {
        double? At(string? g, string suffix = "") => m is null ? null : D(RowOf(r, g)?[m.Key + suffix]);
        switch (name)
        {
            case "value": return Text(m, At(group ?? row));
            case "total": return Text(m, At(null));
            case "share": return Share(r, m, group ?? row) is { } s ? Fmt.Percent(s) : Missing;
            case "prev": return Text(m, At(group ?? row, "Prev"));
            case "change": return At(group ?? row, "Change") is { } c ? Fmt.Change(c) : Missing;
            case "period": return r.Period?.Label ?? Missing;
            case "prevPeriod": return r.ComparePeriod?.Label ?? Missing;
            case "count": return r.Dimensions.Count() == 1 ? Fmt.Number(Groups(r).Count(), 0) : Missing;
            case "top" or "top.value" or "bottom" or "bottom.value":
            {
                JsonObject? found = null;
                double best = 0;
                var top = name.StartsWith("top", StringComparison.Ordinal);
                if (m is not null && r.Dimensions.Count() == 1)
                    foreach (var x in Groups(r))
                        if (D(x[m.Key]) is { } v && (found is null || (top ? v > best : v < best))) (found, best) = (x, v);
                if (found is null) return Missing;
                return name.EndsWith(".value", StringComparison.Ordinal) ? Text(m, best) : LabelOf(found, r.Dimensions.First().Key);
            }
            default: return null;
        }
    }

    // ------------------------------------------------------------------------------------------ reading the result
    /// <summary>The measure a widget reads: its key, else the report's first; null when the report no longer has it.</summary>
    public static ResultColumn? Measure(QueryResult r, string? key) =>
        key is null ? r.Measures.FirstOrDefault() : r.Measures.FirstOrDefault(m => m.Key == key);

    /// <summary>The row of a group, by its label however it is typed (Arabic yeh and kaf, spaces and half-spaces, digits),
    /// in a result of one grouping; for no group, the totals (or a result's only row without groupings).</summary>
    public static JsonObject? RowOf(QueryResult r, string? group)
    {
        var dims = r.Dimensions.ToList();
        if (group is null) return r.Totals ?? (dims.Count == 0 ? r.Rows.FirstOrDefault() : null);
        if (dims.Count != 1) return null;
        var key = Key(group);
        return r.Rows.FirstOrDefault(x => Key(LabelOf(x, dims[0].Key)) == key);
    }

    /// <summary>A group's label as the result writes it (as the web's table does: its value in Persian digits when it has no label).</summary>
    public static string LabelOf(JsonObject row, string dim) =>
        row[dim + "Label"] is JsonValue label ? label.ToString()
        : row[dim] is JsonValue value ? PersianText.ToPersianDigits(value.ToString())
        : "(خالی)";

    /// <summary>A group as it is compared: <see cref="PersianText.Normalize"/> without spaces.</summary>
    public static string Key(string? s) => Spaces().Replace(PersianText.Normalize(s), "");

    private static string LabelIn(QueryResult r, string group) =>
        r.Dimensions.Count() == 1 && RowOf(r, group) is { } x ? LabelOf(x, r.Dimensions.First().Key) : group;

    private static IEnumerable<JsonObject> Groups(QueryResult r) => r.Rows.Where(x => x["isOther"] is null);

    private static double? D(JsonNode? n) => ReportEngine.Num(n) is decimal d ? (double)d : null;

    private static string Text(ResultColumn? m, double? v) =>
        m is null || v is null || m.Format == "date" || m.Type == "date" ? Missing : Fmt.Value(v.Value, m.Format, m.Unit);

    /// <summary>A group's share of the total: of a count or a sum, with a total above zero.</summary>
    private static double? Share(QueryResult r, ResultColumn? m, string? group)
    {
        if (m is null || group is null || !Aggregations.Additive(m.Agg ?? "")) return null;
        var v = D(RowOf(r, group)?[m.Key]);
        var total = D(RowOf(r, null)?[m.Key]);
        return v is not null && total is > 0 ? v / total : null;
    }

    // ------------------------------------------------------------------------------------------ the widgets
    /// <summary>A stat: its number (of its group, else the total) and its label (its title, else the measure's and the group's);
    /// null when the report no longer has its measure.</summary>
    public static StatFigure? StatOf(QueryResult r, string? measure, string? row, string? title)
    {
        if (Measure(r, measure) is not { } m) return null;
        var at = RowOf(r, row);
        var label = !string.IsNullOrWhiteSpace(title) ? title : row is null ? m.Label : $"{m.Label} · {LabelIn(r, row)}";
        var change = D(at?[m.Key + "Change"]) is { } c ? Fmt.Change(c) : null;
        return new StatFigure(label, Text(m, D(at?[m.Key])), change);
    }

    /// <summary>A pictogram: a group's share of the total (of a count or a sum), or a percentage's own; null when it has
    /// neither.</summary>
    public static PictogramFigure? PictogramOf(QueryResult r, string? measure, string? row, int? icons)
    {
        if (Measure(r, measure) is not { } m) return null;
        var of = icons is { } n && IconCounts.Contains(n) ? n : 10;
        double? share;
        if (row is not null && Aggregations.Additive(m.Agg ?? "")) share = Share(r, m, row);
        else if (m.Format == "percent") share = D(RowOf(r, row)?[m.Key]);
        else return null;
        if (share is not { } s) return new PictogramFigure(0, of, Missing, Missing);
        s = Math.Clamp(s, 0, 1);
        var filled = (int)Math.Round(s * of, MidpointRounding.AwayFromZero);
        return new PictogramFigure(filled, of, Fmt.Percent(s), $"{Fmt.Number(filled, 0)} از هر {Fmt.Number(of, 0)}");
    }

    /// <summary>A pair: the widget's group (else the total) against its second group, else this period against the compared
    /// one; null when it has neither.</summary>
    public static CompareFigure? CompareOf(QueryResult r, string? measure, string? row, string? other)
    {
        if (Measure(r, measure) is not { } m) return null;
        double? a, b;
        string aLabel, bLabel;
        if (other is not null)
        {
            (a, b) = (D(RowOf(r, row)?[m.Key]), D(RowOf(r, other)?[m.Key]));
            (aLabel, bLabel) = (row is null ? m.Label : LabelIn(r, row), LabelIn(r, other));
        }
        else
        {
            if (r.ComparePeriod is null) return null;
            var at = RowOf(r, row);
            (a, b) = (D(at?[m.Key]), D(at?[m.Key + "Prev"]));
            (aLabel, bLabel) = (r.Period?.Label ?? m.Label, r.ComparePeriod.Label);
        }
        string? sentence = null;
        if (a is { } x && b is { } y)
        {
            if (x == y) sentence = $"{aLabel} و {bLabel} برابرند";
            else if (y != 0)
            {
                var ratio = (x - y) / Math.Abs(y);
                sentence = $"{aLabel} {Fmt.Percent(Math.Abs(ratio))} {(ratio > 0 ? "بیشتر" : "کمتر")} از {bLabel}";
            }
        }
        return new CompareFigure(new FigureValue(aLabel, Text(m, a)), new FigureValue(bLabel, Text(m, b)), sentence);
    }

    /// <summary>What a number widget shows, in a sentence (its sheet's text in the dashboard's Excel file and in the email of a
    /// scheduled delivery); null for any other widget, or one that cannot be drawn.</summary>
    public static string? Sentence(JsonObject w, QueryResult r)
    {
        string? measure = w.Str("measure"), row = w.Str("row"), title = w.Str("title");
        switch (w.Str("type"))
        {
            case "stat":
                return StatOf(r, measure, row, title) is { } s
                    ? $"{s.Label}: {s.Text}" + (s.Change is { } c ? $" ({c}{(r.ComparePeriod is { } cp ? $" نسبت به {cp.Label}" : "")})" : "")
                    : null;
            case "pictogram":
                return PictogramOf(r, measure, row, Int(w["icons"])) is { } p && StatOf(r, measure, row, title) is { } label
                    ? $"{label.Label}: {p.Caption} ({p.Share})"
                    : null;
            case "compare":
                return CompareOf(r, measure, row, w.Str("other")) is { } pair
                    ? $"{(string.IsNullOrWhiteSpace(title) ? "" : title + ": ")}{pair.A.Label}: {pair.A.Text}، {pair.B.Label}: {pair.B.Text}"
                      + (pair.Sentence is { } said ? $" ({said})" : "")
                    : null;
            case "callout":
                return w.Str("text") is { } text ? Fill(text, r, measure, row) : null;
            default:
                return null;
        }
    }

    [GeneratedRegex(@"\{([^{}:]*)(?::([^{}]*))?\}")] private static partial Regex Token();
    [GeneratedRegex(@"[0-9٠-٩۰-۹]+")] private static partial Regex Digits();
    /// <summary>A number as it is typed: digits, with what joins them (a fraction, a grouping, a date, a time) and a percent sign.</summary>
    [GeneratedRegex(@"[0-9٠-٩۰-۹]+(?:[.,٫٬/:][0-9٠-٩۰-۹]+)*[%٪]?")] private static partial Regex TypedNumber();
    [GeneratedRegex(@"^(1[34][0-9]{2}|19[0-9]{2}|20[0-9]{2})$")] private static partial Regex Year();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^m[0-9]{1,2}$")] private static partial Regex MeasureKey();
}
