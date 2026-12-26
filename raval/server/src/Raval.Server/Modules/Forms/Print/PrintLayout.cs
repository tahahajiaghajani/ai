using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Print;

/// <summary>
/// A block of a print template: a heading or a paragraph (text with <c>{{key}}</c> placeholders), fields (some, or all the
/// reader may see in the form's order: sections as headings, grids as tables, images drawn), a block repeated over a grid's
/// rows (a table of its columns, or a paragraph per row with the row's <c>{{column}}</c> and <c>{{$index}}</c>), a rule,
/// or signature boxes.
/// </summary>
public sealed record PrintBlock(string Type)
{
    public string? Text { get; init; }
    public string? Title { get; init; }
    public IReadOnlyList<string> Fields { get; init; } = [];
    public string? Field { get; init; }
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<string> Labels { get; init; } = [];
}

/// <summary>
/// How a record's PDF is laid out (<c>forms.print_templates.body</c>, the web's <c>PrintBody</c> in
/// <c>modules/forms/print/api.ts</c>): the page turned or not, and its blocks in order. <see cref="Parse"/> reads a stored
/// body leniently (what it does not know is left out); <see cref="Check"/> refuses a body being saved, field by field.
/// </summary>
public sealed partial record PrintLayout(bool Landscape, IReadOnlyList<PrintBlock> Blocks)
{
    public static readonly string[] Types = ["heading", "text", "fields", "repeat", "divider", "signatures"];
    public const int MaxBlocks = 100;
    public const int MaxText = 4000;
    public const int MaxTitle = 200;
    public const int MaxName = 120;
    public const int MaxSignatures = 4;
    public const int MaxLabel = 60;

    /// <summary>No template chosen (or none made): the record's title, then every field the reader may see.</summary>
    public static readonly PrintLayout Default = new(false, [new PrintBlock("heading") { Text = "{{$title}}" }, new PrintBlock("fields")]);

    /// <summary>Values of the record and of the print that every text may name (the web's <c>PRINT_SYSTEM</c>).</summary>
    public static readonly IReadOnlyDictionary<string, string> SystemKeys = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["$number"] = "شماره", ["$title"] = "عنوان", ["$status"] = "وضعیت", ["$createdAt"] = "زمان ثبت", ["$updatedAt"] = "آخرین تغییر",
        ["$submittedAt"] = "زمان ارسال", ["$createdBy"] = "ثبت‌کننده", ["$updatedBy"] = "آخرین ویرایشگر", ["$owner"] = "مالک",
        ["$form"] = "نام فرم", ["$org"] = "نام سازمان", ["$today"] = "تاریخ چاپ", ["$printedBy"] = "چاپ‌کننده", ["$version"] = "نسخهٔ رکورد",
    };

    /// <summary>The number of a row in a repeated block's text.</summary>
    public const string Index = "$index";

    [GeneratedRegex(@"\{\{\s*([A-Za-z$][A-Za-z0-9_]*)\s*\}\}")]
    public static partial Regex Placeholder();

    /// <summary>The keys a text names (<c>{{key}}</c>).</summary>
    public static IEnumerable<string> Names(string? text) =>
        string.IsNullOrEmpty(text) ? [] : Placeholder().Matches(text).Select(m => m.Groups[1].Value);

    /// <summary>The text with each placeholder replaced by what <paramref name="value"/> gives for its key.</summary>
    public static string Fill(string? text, Func<string, string> value) =>
        string.IsNullOrEmpty(text) ? "" : Placeholder().Replace(text, m => value(m.Groups[1].Value));

    // ------------------------------------------------------------------------------------------------ reading

    /// <summary>A stored body as the renderer reads it: unknown blocks and values left out, texts and lists cut to their limits.</summary>
    public static PrintLayout Parse(JsonObject? body)
    {
        if (body is null) return Default;
        var blocks = new List<PrintBlock>();
        foreach (var node in (body["blocks"] as JsonArray ?? []).Take(MaxBlocks))
        {
            if (node is not JsonObject o || J.Str(o, "type") is not { } type || !Types.Contains(type, StringComparer.Ordinal)) continue;
            blocks.Add(new PrintBlock(type)
            {
                Text = Cut(J.Str(o, "text"), MaxText),
                Title = Cut(J.Str(o, "title"), MaxTitle),
                Fields = Strings(o["fields"]),
                Field = J.Str(o, "field"),
                Columns = Strings(o["columns"]),
                Labels = Strings(o["labels"]).Take(MaxSignatures).Select(l => Cut(l, MaxLabel)!).ToList(),
            });
        }
        return new PrintLayout(J.Str(body, "orientation") == "landscape", blocks);
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray a ? a.Select(J.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).Distinct(StringComparer.Ordinal).Take(500).ToList() : [];

    // ------------------------------------------------------------------------------------------------ checking

    /// <summary>
    /// What is wrong with a template being saved, by its place (<c>name</c>, <c>orientation</c>, <c>blocks</c>,
    /// <c>blocks[2].text</c> …); empty when it may be saved. Fields are those of <paramref name="schemas"/> (the form's
    /// published version and its draft: a template may name a field about to be published).
    /// </summary>
    public static Dictionary<string, string[]> Check(string? name, JsonObject? body, IReadOnlyList<ParsedSchema> schemas)
    {
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        void Add(string key, string message) => errors[key] = errors.TryGetValue(key, out var list) ? [.. list, message] : [message];

        if (string.IsNullOrWhiteSpace(name)) Add("name", "نام قالب لازم است.");
        else if (name.Trim().Length > MaxName) Add("name", $"نام قالب حداکثر {Fa(MaxName)} نویسه است.");
        if (body is null)
        {
            Add("blocks", "قالب دست‌کم یک بخش لازم دارد.");
            return errors;
        }
        if (body["orientation"] is { } orientation && J.Text(orientation) is not ("portrait" or "landscape"))
            Add("orientation", "جهت صفحه باید عمودی یا افقی باشد.");
        if (body["blocks"] is not JsonArray blocks || blocks.Count == 0)
        {
            Add("blocks", "قالب دست‌کم یک بخش لازم دارد.");
            return errors;
        }
        if (blocks.Count > MaxBlocks) Add("blocks", $"قالب حداکثر {Fa(MaxBlocks)} بخش دارد.");

        FieldDef? FieldOf(string key) => schemas.Select(s => s.Field(key)).FirstOrDefault(f => f is not null);
        void Texts(string at, string? text, FieldDef? grid)
        {
            if (text is { Length: > MaxText }) Add(at, $"متن حداکثر {Fa(MaxText)} نویسه است.");
            foreach (var key in Names(text).Distinct(StringComparer.Ordinal))
            {
                if (SystemKeys.ContainsKey(key) || FieldOf(key) is not null) continue;
                if (grid is not null && (key == Index || grid.Components?.Any(c => c.Key == key) == true)) continue;
                Add(at, grid is null
                    ? $"«{{{{{key}}}}}» نه فیلدی از این فرم است و نه از مقادیر سامانه."
                    : $"«{{{{{key}}}}}» نه ستونی از «{grid.Label}» است، نه فیلدی از این فرم و نه از مقادیر سامانه.");
            }
        }

        for (var i = 0; i < Math.Min(blocks.Count, MaxBlocks); i++)
        {
            var at = $"blocks[{i}]";
            if (blocks[i] is not JsonObject b || J.Str(b, "type") is not { } type)
            {
                Add(at, "بخش نوع ندارد.");
                continue;
            }
            if (J.Str(b, "title") is { Length: > MaxTitle }) Add(at + ".title", $"عنوان حداکثر {Fa(MaxTitle)} نویسه است.");
            switch (type)
            {
                case "heading" or "text":
                {
                    var text = J.Str(b, "text");
                    if (string.IsNullOrWhiteSpace(text)) Add(at + ".text", "متن این بخش خالی است.");
                    else Texts(at + ".text", text, null);
                    break;
                }
                case "fields":
                    foreach (var key in Strings(b["fields"]))
                        if (FieldOf(key) is null) Add(at + ".fields", $"«{key}» فیلدی از این فرم نیست.");
                    break;
                case "repeat":
                {
                    var key = J.Str(b, "field");
                    var grid = string.IsNullOrWhiteSpace(key) ? null : FieldOf(key);
                    if (string.IsNullOrWhiteSpace(key)) Add(at + ".field", "جدولی را که این بخش برای هر ردیفش تکرار می‌شود انتخاب کنید.");
                    else if (grid?.Type != "grid") Add(at + ".field", $"«{key}» جدولی از این فرم نیست.");
                    if (grid?.Type != "grid") break;
                    foreach (var column in Strings(b["columns"]))
                        if (grid.Components?.Any(c => c.Key == column) != true) Add(at + ".columns", $"«{column}» ستونی از «{grid.Label}» نیست.");
                    Texts(at + ".text", J.Str(b, "text"), grid);
                    break;
                }
                case "divider":
                    break;
                case "signatures":
                {
                    var labels = b["labels"] as JsonArray ?? [];
                    if (labels.Count is 0 or > MaxSignatures) Add(at + ".labels", $"یک تا {Fa(MaxSignatures)} جای امضا لازم است.");
                    if (labels.Any(l => string.IsNullOrWhiteSpace(J.Text(l)) || J.Text(l)!.Length > MaxLabel))
                        Add(at + ".labels", $"عنوان هر جای امضا لازم است و حداکثر {Fa(MaxLabel)} نویسه.");
                    break;
                }
                default:
                    Add(at + ".type", $"نوع بخش «{type}» شناخته نیست.");
                    break;
            }
        }
        return errors;
    }

    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));
}
