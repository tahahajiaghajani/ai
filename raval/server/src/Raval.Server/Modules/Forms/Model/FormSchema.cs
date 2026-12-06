using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Conditions;

namespace Raval.Modules.Forms.Model;

/// <summary>Field types of the form schema (same list as web/src/components/forms/schema.ts) and their families.</summary>
public static class FieldTypes
{
    public static readonly string[] All =
    [
        "text", "textarea", "richtext", "number", "currency", "percent", "email", "mobile", "phone",
        "nationalCode", "legalId", "sheba", "card", "postalCode",
        "date", "datetime", "time",
        "select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating", "slider",
        "user", "users", "group", "orgUnit",
        "file", "files", "image", "signature",
        "lookup", "grid", "calc", "html", "divider", "hidden", "autonumber",
    ];

    public static readonly string[] Containers = ["section", "columns", "tabs"];

    public static readonly HashSet<string> NonValue = ["html", "divider"];
    public static readonly HashSet<string> Numeric = ["number", "currency", "percent", "rating", "slider"];
    public static readonly HashSet<string> Boolean = ["checkbox", "switch"];
    public static readonly HashSet<string> Arrays = ["multiselect", "checkboxes", "users", "files", "grid"];
    public static readonly HashSet<string> Choice = ["select", "radio", "multiselect", "checkboxes"];
    public static readonly HashSet<string> Principals = ["user", "users", "group", "orgUnit"];
    public static readonly HashSet<string> Files = ["file", "files", "image", "signature"];
    public static readonly HashSet<string> Computed = ["calc", "autonumber"];

    /// <summary>Text-like values: missing ones read as "" in expressions (web and server alike).</summary>
    public static readonly HashSet<string> TextLike =
    [
        "text", "textarea", "richtext", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
        "date", "datetime", "time", "select", "radio", "autonumber",
    ];

    /// <summary>Types whose value is one scalar (can be unique, indexed, sorted, suggested).</summary>
    public static readonly HashSet<string> Scalar =
    [
        "text", "textarea", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card", "postalCode",
        "number", "currency", "percent", "rating", "slider", "date", "datetime", "time", "select", "radio", "checkbox", "switch",
        "calc", "hidden", "autonumber", "lookup", "user", "group", "orgUnit",
    ];

    public static readonly HashSet<string> Multiple = ["multiselect", "checkboxes", "users", "files"];

    public static bool IsContainer(string? type) => type is "section" or "columns" or "tabs";
    public static bool Known(string? type) => type is not null && All.Contains(type);

    public static readonly Dictionary<string, string> Labels = new()
    {
        ["text"] = "متن کوتاه", ["textarea"] = "متن بلند", ["richtext"] = "متن قالب‌دار", ["number"] = "عدد", ["currency"] = "مبلغ (ریال)",
        ["percent"] = "درصد", ["email"] = "ایمیل", ["mobile"] = "تلفن همراه", ["phone"] = "تلفن", ["nationalCode"] = "کد ملی",
        ["legalId"] = "شناسهٔ ملی", ["sheba"] = "شبا", ["card"] = "شمارهٔ کارت", ["postalCode"] = "کد پستی", ["date"] = "تاریخ",
        ["datetime"] = "تاریخ و ساعت", ["time"] = "ساعت", ["select"] = "فهرست کشویی", ["multiselect"] = "چندانتخابی", ["radio"] = "گزینه‌ای",
        ["checkbox"] = "تیک", ["checkboxes"] = "چند تیک", ["switch"] = "روشن/خاموش", ["rating"] = "امتیاز", ["slider"] = "اسلایدر",
        ["user"] = "کاربر", ["users"] = "چند کاربر", ["group"] = "گروه", ["orgUnit"] = "واحد سازمانی", ["file"] = "فایل",
        ["files"] = "چند فایل", ["image"] = "تصویر", ["signature"] = "امضا", ["lookup"] = "ارجاع به فرم دیگر", ["grid"] = "جدول تکرارشونده",
        ["calc"] = "محاسباتی", ["html"] = "متن ثابت", ["divider"] = "جداکننده", ["hidden"] = "پنهان", ["autonumber"] = "شمارهٔ خودکار",
    };

    /// <summary>How SQL reads a field of this type (conditions, sorting, indexes).</summary>
    public static FieldKind Kind(string type) => type switch
    {
        "number" or "currency" or "percent" or "rating" or "slider" => FieldKind.Number,
        "date" or "datetime" => FieldKind.Date,
        "checkbox" or "switch" => FieldKind.Bool,
        "multiselect" or "checkboxes" or "users" => FieldKind.TextArray,
        "grid" or "files" => FieldKind.Json,
        _ => FieldKind.Text,
    };
}

public sealed record OptionDef(string Value, string Label);

public sealed class OptionsSourceDef
{
    public string FormKey { get; init; } = "";
    public string ValueField { get; init; } = "";
    public string LabelField { get; init; } = "";
    public JsonNode? Filter { get; init; }
    public string? DependsOnField { get; init; }
    public string? DependsOnTarget { get; init; }
}

public sealed class ValidationDef
{
    public double? Min { get; init; }
    public double? Max { get; init; }
    public int? MinLength { get; init; }
    public int? MaxLength { get; init; }
    public string? Pattern { get; init; }
    public string? PatternMessage { get; init; }
    public string? Expr { get; init; }
    public string? ExprMessage { get; init; }
}

public sealed record PrincipalRefDef(string Type, Guid? Id, string? Name);

public sealed class FieldAccessDef
{
    public List<PrincipalRefDef> HiddenFor { get; init; } = [];
    public List<PrincipalRefDef> ReadOnlyFor { get; init; } = [];
}

/// <summary>A field of the schema (a value component; containers are flattened away).</summary>
public sealed class FieldDef
{
    public string Type { get; init; } = "text";
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Placeholder { get; init; }
    public string? Help { get; init; }
    public bool Required { get; init; }
    public JsonNode? Default { get; init; }
    /// <summary>An expression giving the value a new record starts with (evaluated once, by the server, for the person who
    /// creates it: <see cref="Validation.FormValidator.Defaults"/>); <see cref="Default"/> when it gives nothing.</summary>
    public string? DefaultExpr { get; init; }
    public ValidationDef? Validation { get; init; }
    public string? VisibleIf { get; init; }
    public string? RequiredIf { get; init; }
    public string? ReadOnlyIf { get; init; }
    public string? Calc { get; init; }
    public List<OptionDef>? Options { get; init; }
    public OptionsSourceDef? OptionsSource { get; init; }
    /// <summary>grid: its columns</summary>
    public List<FieldDef>? Components { get; init; }
    public int? MinRows { get; init; }
    public int? MaxRows { get; init; }
    public List<string>? Totals { get; init; }
    public bool? ShowWords { get; init; }
    public int? Decimals { get; init; }
    public bool Sensitive { get; init; }
    public string? Mask { get; init; }
    public FieldAccessDef? Access { get; init; }
    public bool Unique { get; init; }
    public bool Indexed { get; init; }
    /// <summary>user/users: the people in it are responsible for the record («مسئول») and watch it (Collaboration).</summary>
    public bool Responsible { get; init; }
    public string? Content { get; init; }
    public int? Width { get; init; }
    public string? Accept { get; init; }
    public double? MaxSizeMb { get; init; }

    public bool HasStaticOptions => Options is { Count: > 0 } && OptionsSource is null;
    public bool IsMultiple => FieldTypes.Multiple.Contains(Type);

    public string? OptionLabel(string? value) =>
        value is null ? null : Options?.FirstOrDefault(o => o.Value == value)?.Label ?? value;
}

/// <summary>A field with the visibility conditions of the containers it sits in.</summary>
public sealed record FieldEntry(FieldDef Field, IReadOnlyList<string> ContainerConditions);

public sealed class NumberingDef
{
    public bool Enabled { get; init; } = true;
    public string Prefix { get; init; } = "";
    public bool Yearly { get; init; } = true;
    public int Digits { get; init; } = 5;
}

public sealed class FormSettingsDef
{
    public NumberingDef Numbering { get; init; } = new();
    public string? TitleTemplate { get; init; }
    public string? SubmitLabel { get; init; }
    public bool AllowDraft { get; init; } = true;
    /// <summary>all | own</summary>
    public string ItemRead { get; init; } = "all";
    /// <summary>all | own | none</summary>
    public string ItemEdit { get; init; } = "all";
    /// <summary>A draft of an older version moves to the current version when it is submitted (settings.upgrade.drafts,
    /// on unless turned off): it is checked and saved by the rules people fill the form by now.</summary>
    public bool UpgradeDrafts { get; init; } = true;
    /// <summary>A full edit of a record of an older version saves it under the current version (settings.upgrade.edits);
    /// unset, lists do (their items follow the list's columns) and forms do not (a record keeps the version it was
    /// submitted with until it is moved: RecordStore.Upgrade).</summary>
    public bool? UpgradeEdits { get; init; }

    /// <summary>Whether a full edit of a record of an older version of a form of <paramref name="kind"/> moves it.</summary>
    public bool EditsMove(string kind) => UpgradeEdits ?? kind == "list";
}

/// <summary>
/// A parsed form schema (format: web/src/components/forms/schema.ts). Parsing is lenient: unknown or malformed
/// components are skipped here and reported by <see cref="Validation.FormLinter"/>.
/// </summary>
public sealed class ParsedSchema
{
    public JsonObject Raw { get; }
    public IReadOnlyList<FieldEntry> Entries { get; }
    public IReadOnlyDictionary<string, FieldEntry> ByKey { get; }
    public FormSettingsDef Settings { get; }

    private ParsedSchema(JsonObject raw, List<FieldEntry> entries, FormSettingsDef settings)
    {
        Raw = raw;
        Entries = entries;
        var map = new Dictionary<string, FieldEntry>(StringComparer.Ordinal);
        foreach (var e in entries) map.TryAdd(e.Field.Key, e);
        ByKey = map;
        Settings = settings;
    }

    public IEnumerable<FieldDef> Fields => Entries.Select(e => e.Field);
    public FieldDef? Field(string key) => ByKey.TryGetValue(key, out var e) ? e.Field : null;

    private static readonly ConditionalWeakTable<JsonObject, ParsedSchema> Cache = new();

    /// <summary>Parses (cached per JsonObject instance — callers must not mutate a schema after parsing it).</summary>
    public static ParsedSchema Parse(JsonObject schema)
    {
        if (Cache.TryGetValue(schema, out var hit)) return hit;
        var entries = new List<FieldEntry>();
        Walk(schema["components"] as JsonArray, [], entries, 0);
        var parsed = new ParsedSchema(schema, entries, ParseSettings(schema["settings"] as JsonObject));
        Cache.AddOrUpdate(schema, parsed);
        return parsed;
    }

    private static void Walk(JsonArray? list, List<string> conditions, List<FieldEntry> into, int depth)
    {
        if (list is null || depth > 12) return;
        foreach (var node in list)
        {
            if (node is not JsonObject c) continue;
            var type = J.Str(c, "type");
            if (FieldTypes.IsContainer(type))
            {
                var cond = J.Str(c, "visibleIf");
                var inner = string.IsNullOrWhiteSpace(cond) ? conditions : [.. conditions, cond!];
                switch (type)
                {
                    case "section":
                        Walk(c["components"] as JsonArray, inner, into, depth + 1);
                        break;
                    case "columns":
                        if (c["columns"] is JsonArray cols)
                            foreach (var col in cols.OfType<JsonObject>()) Walk(col["components"] as JsonArray, inner, into, depth + 1);
                        break;
                    case "tabs":
                        if (c["tabs"] is JsonArray tabs)
                            foreach (var tab in tabs.OfType<JsonObject>()) Walk(tab["components"] as JsonArray, inner, into, depth + 1);
                        break;
                }
                continue;
            }
            if (!FieldTypes.Known(type) || FieldTypes.NonValue.Contains(type!)) continue;
            var f = ParseField(c, allowGrid: true);
            if (f is not null) into.Add(new FieldEntry(f, conditions));
        }
    }

    public static FieldDef? ParseField(JsonObject c, bool allowGrid)
    {
        var type = J.Str(c, "type");
        var key = J.Str(c, "key");
        if (!FieldTypes.Known(type) || string.IsNullOrWhiteSpace(key)) return null;
        if (type == "grid" && !allowGrid) return null;
        List<FieldDef>? columns = null;
        if (type == "grid" && c["components"] is JsonArray cols)
            columns = cols.OfType<JsonObject>().Select(x => ParseField(x, allowGrid: false)).Where(x => x is not null && !FieldTypes.NonValue.Contains(x.Type)).ToList()!;
        return new FieldDef
        {
            Type = type!,
            Key = key!,
            Label = J.Str(c, "label") ?? key!,
            Placeholder = J.Str(c, "placeholder"),
            Help = J.Str(c, "help"),
            Required = J.Bool(c, "required"),
            Default = c["default"]?.DeepClone(),
            DefaultExpr = J.Str(c, "defaultExpr"),
            Validation = c["validation"] is JsonObject v ? new ValidationDef
            {
                Min = J.Num(v, "min"),
                Max = J.Num(v, "max"),
                MinLength = J.Int(v, "minLength"),
                MaxLength = J.Int(v, "maxLength"),
                Pattern = J.Str(v, "pattern"),
                PatternMessage = J.Str(v, "patternMessage"),
                Expr = J.Str(v, "expr"),
                ExprMessage = J.Str(v, "exprMessage"),
            } : null,
            VisibleIf = J.Str(c, "visibleIf"),
            RequiredIf = J.Str(c, "requiredIf"),
            ReadOnlyIf = J.Str(c, "readOnlyIf"),
            Calc = J.Str(c, "calc"),
            Options = c["options"] is JsonArray opts
                ? opts.OfType<JsonObject>().Select(o => new OptionDef(J.Text(o["value"]) ?? "", J.Str(o, "label") ?? J.Text(o["value"]) ?? "")).ToList()
                : null,
            OptionsSource = c["optionsSource"] is JsonObject src && J.Str(src, "formKey") is { Length: > 0 } fk ? new OptionsSourceDef
            {
                FormKey = fk,
                ValueField = J.Str(src, "valueField") ?? "",
                LabelField = J.Str(src, "labelField") ?? J.Str(src, "valueField") ?? "",
                Filter = src["filter"]?.DeepClone(),
                DependsOnField = (src["dependsOn"] as JsonObject) is { } d1 ? J.Str(d1, "field") : null,
                DependsOnTarget = (src["dependsOn"] as JsonObject) is { } d2 ? J.Str(d2, "targetField") : null,
            } : null,
            Components = columns,
            // whole rows, as the browser compares a count with the limit: «at least 0.5» is at least one, «at most 2.5» at most two
            MinRows = J.Whole(c, "minRows", Math.Ceiling),
            MaxRows = J.Whole(c, "maxRows", Math.Floor),
            Totals = c["totals"] is JsonArray t ? t.Select(J.Text).OfType<string>().ToList() : null,
            ShowWords = c.ContainsKey("showWords") ? J.Bool(c, "showWords") : null,
            Decimals = J.Int(c, "decimals"),
            Sensitive = J.Bool(c, "sensitive"),
            Mask = J.Str(c, "mask"),
            Access = c["access"] is JsonObject a ? new FieldAccessDef
            {
                HiddenFor = Principals(a["hiddenFor"]),
                ReadOnlyFor = Principals(a["readOnlyFor"]),
            } : null,
            Unique = J.Bool(c, "unique"),
            Indexed = J.Bool(c, "indexed"),
            Responsible = J.Bool(c, "responsible"),
            Content = J.Str(c, "content"),
            Width = J.Int(c, "width"),
            Accept = J.Str(c, "accept"),
            MaxSizeMb = J.Num(c, "maxSizeMb"),
        };
    }

    private static List<PrincipalRefDef> Principals(JsonNode? n) =>
        n is JsonArray arr
            ? arr.OfType<JsonObject>().Select(p => new PrincipalRefDef(J.Str(p, "type") ?? "", Guid.TryParse(J.Str(p, "id"), out var g) ? g : null, J.Str(p, "name"))).ToList()
            : [];

    public static FormSettingsDef ParseSettings(JsonObject? s)
    {
        if (s is null) return new FormSettingsDef();
        var n = s["numbering"] as JsonObject;
        var item = s["itemLevel"] as JsonObject;
        var upgrade = s["upgrade"] as JsonObject;
        return new FormSettingsDef
        {
            Numbering = n is null ? new NumberingDef() : new NumberingDef
            {
                Enabled = !n.ContainsKey("enabled") || J.Bool(n, "enabled"),
                Prefix = J.Str(n, "prefix") ?? "",
                Yearly = !n.ContainsKey("yearly") || J.Bool(n, "yearly"),
                Digits = Math.Clamp(J.Int(n, "digits") ?? 5, 1, 12),
            },
            TitleTemplate = J.Str(s, "titleTemplate"),
            SubmitLabel = J.Str(s, "submitLabel"),
            AllowDraft = !s.ContainsKey("allowDraft") || J.Bool(s, "allowDraft"),
            ItemRead = J.Str(item ?? [], "read") is "own" ? "own" : "all",
            ItemEdit = J.Str(item ?? [], "edit") switch { "own" => "own", "none" => "none", _ => "all" },
            UpgradeDrafts = upgrade is null || !upgrade.ContainsKey("drafts") || J.Bool(upgrade, "drafts"),
            UpgradeEdits = upgrade?["edits"] is JsonValue ? J.Bool(upgrade, "edits") : null,
        };
    }
}

/// <summary>Lenient readers of JSON nodes.</summary>
public static class J
{
    public static string? Str(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? Text(v) : null;

    public static string? Text(JsonNode? v) => v switch
    {
        JsonValue x when x.GetValueKind() == JsonValueKind.String => x.GetValue<string>(),
        JsonValue x when x.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => x.ToJsonString(),
        _ => null,
    };

    public static bool Bool(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) && v is JsonValue x &&
        (x.GetValueKind() == JsonValueKind.True || (x.GetValueKind() == JsonValueKind.String && x.GetValue<string>() is "true"));

    public static double? Num(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? Num(v) : null;

    public static double? Num(JsonNode? v)
    {
        if (v is not JsonValue x) return null;
        if (x.GetValueKind() == JsonValueKind.Number) return Double(x);
        if (x.GetValueKind() == JsonValueKind.String && double.TryParse(x.GetValue<string>(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)) return d;
        return null;
    }

    /// <summary>A JSON number as double, whatever CLR type the node holds (long, int, decimal, double or an element).</summary>
    public static double Double(JsonValue x) =>
        x.TryGetValue<double>(out var d) ? d
        : x.TryGetValue<long>(out var l) ? l
        : x.TryGetValue<int>(out var i) ? i
        : x.TryGetValue<decimal>(out var m) ? (double)m
        : double.TryParse(x.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? p : double.NaN;

    public static int? Int(JsonObject o, string key) => Num(o, key) is { } d && !double.IsNaN(d) && Math.Abs(d) < int.MaxValue ? (int)d : null;

    /// <summary>A count limit as a whole number, rounded the way a comparison of a count with it reads it (web: FormRenderer
    /// checkGrid): <see cref="Math.Ceiling(double)"/> for a minimum, <see cref="Math.Floor(double)"/> for a maximum.</summary>
    public static int? Whole(JsonObject o, string key, Func<double, double> round) =>
        Num(o, key) is { } d && !double.IsNaN(d) && Math.Abs(d) < int.MaxValue ? (int)round(d) : null;
}

/// <summary>Columns and fields every record has besides its data (names start with $ so they never clash with field keys).</summary>
public static class SystemFields
{
    public sealed record Def(string Key, string Label, string Sql, FieldKind Kind, string Type);

    public static readonly IReadOnlyList<Def> All =
    [
        new("$number", "شماره", "r.number", FieldKind.Text, "text"),
        new("$title", "عنوان", "r.title", FieldKind.Text, "text"),
        new("$status", "وضعیت", "r.status", FieldKind.Text, "select"),
        new("$createdAt", "تاریخ ثبت", "r.created_at", FieldKind.Date, "datetime"),
        new("$updatedAt", "آخرین تغییر", "r.updated_at", FieldKind.Date, "datetime"),
        new("$createdBy", "ثبت‌کننده", "r.created_by", FieldKind.Uuid, "user"),
        new("$owner", "مالک", "r.owner_id", FieldKind.Uuid, "user"),
        new("$orgUnit", "واحد ثبت‌کننده", "r.org_unit_id", FieldKind.Uuid, "orgUnit"),
        new("$updatedBy", "آخرین ویرایشگر", "r.updated_by", FieldKind.Uuid, "user"),
    ];

    public static readonly IReadOnlyDictionary<string, Def> ByKey = All.ToDictionary(d => d.Key);

    public static readonly Dictionary<string, string> StatusLabels = new()
    {
        ["draft"] = "پیش‌نویس", ["submitted"] = "ثبت‌شده", ["archived"] = "بایگانی",
    };
}

/// <summary>Parsed schemas of published versions (immutable) shared by the module.</summary>
public sealed class SchemaCache
{
    private readonly ConcurrentDictionary<(Guid, int), (JsonObject Raw, ParsedSchema Parsed)> _versions = new();

    public bool TryGet(Guid formId, int version, out (JsonObject Raw, ParsedSchema Parsed) hit) => _versions.TryGetValue((formId, version), out hit);

    public static (JsonObject Raw, ParsedSchema Parsed) Entry(JsonObject raw) => (raw, ParsedSchema.Parse(raw));

    public void Store(Guid formId, int version, (JsonObject Raw, ParsedSchema Parsed) entry) => _versions[(formId, version)] = entry;
}
