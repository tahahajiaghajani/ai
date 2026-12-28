using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    /// <summary>How SQL reads a field (a lookup of several records is a list of their values).</summary>
    public static FieldKind Kind(FieldDef f) => f.Type == "lookup" && f.Multiple ? FieldKind.TextArray : Kind(f.Type);

    /// <summary>Fields a lookup may fill (<see cref="FieldDef.Fill"/>): one stored value of the record's own, not a
    /// calculation, a list of rows, files (they belong to one record) or another lookup.</summary>
    public static bool Fillable(string type) =>
        Known(type) && !Computed.Contains(type) && !NonValue.Contains(type) && !Files.Contains(type) && type is not ("grid" or "lookup");

    /// <summary>Whether a field of the source form can fill a field of this type: the same type, numbers into numbers, or
    /// anything but rows and files as its text into a text field.</summary>
    public static bool FillsInto(FieldDef source, FieldDef target) =>
        !Files.Contains(source.Type) && source.Type != "grid" && !NonValue.Contains(source.Type) &&
        (source.Type == target.Type || (Numeric.Contains(source.Type) && Numeric.Contains(target.Type)) || target.Type is "text" or "textarea");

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
    /// <summary>unique: other fields of the record taken with this one — the combination is what must not repeat.</summary>
    public IReadOnlyList<string>? UniqueWith { get; init; }
    /// <summary>unique: a condition (<see cref="Condition"/>) of the records the uniqueness holds among; a record it does not
    /// hold for is not checked («only among open requests»).</summary>
    public JsonNode? UniqueWhere { get; init; }
    /// <summary>unique: the message of a repeated value (Persian), instead of the default one.</summary>
    public string? UniqueMessage { get; init; }
    public bool Indexed { get; init; }
    /// <summary>user/users: the people in it are responsible for the record («مسئول») and watch it (Collaboration).</summary>
    public bool Responsible { get; init; }
    public string? Content { get; init; }
    public int? Width { get; init; }
    public string? Accept { get; init; }
    public double? MaxSizeMb { get; init; }
    /// <summary>lookup: several records of the source form (the value is a list of {value, label, recordId}).</summary>
    public bool Multiple { get; init; }
    /// <summary>lookup (of one record): fields of this form filled from the chosen record — target key → the source form's
    /// field — on the server, as the person saving may read that record (RecordStore.ReadSource).</summary>
    public IReadOnlyDictionary<string, string>? Fill { get; init; }
    /// <summary>The lookup that fills this field (<see cref="Fill"/>): its value is derived, read-only as a calculation is.</summary>
    public string? FilledBy { get; internal set; }

    public bool HasStaticOptions => Options is { Count: > 0 } && OptionsSource is null;
    public bool IsMultiple => FieldTypes.Multiple.Contains(Type) || (Type == "lookup" && Multiple);
    /// <summary>A list value (grid, multi-select, check boxes, people, files, a lookup of several records): a missing one
    /// reads as [] in expressions and an empty one is missing.</summary>
    public bool IsList => FieldTypes.Arrays.Contains(Type) || (Type == "lookup" && Multiple);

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
    /// <summary>Named checks over other records (<c>settings.checks</c>), run when a record is saved or checked.</summary>
    public IReadOnlyList<RecordCheckDef> Checks { get; init; } = [];
    /// <summary>External inquiries (<c>settings.inquiries</c>), made when people save a record or check it.</summary>
    public IReadOnlyList<InquiryDef> Inquiries { get; init; } = [];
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

/// <summary>A pair of a named check: <see cref="Field"/> of the counted records (or one of their system fields) holds the
/// value <see cref="Value"/>, a field of the record being saved, holds.</summary>
public sealed record CheckMatchDef(string Field, string Value);

/// <summary>
/// A named check (<c>settings.checks</c>): an RQL count over the records of another form — or of this one (<see cref="Form"/>
/// empty), the record itself left out — that match <see cref="Where"/> and whose <see cref="Match"/> fields hold this record's
/// values. The count must stay within <see cref="Min"/> and <see cref="Max"/> (at most 0 when neither is given: «no open
/// request for this customer»), or the save is refused with <see cref="Message"/> at <see cref="Field"/> (the form's own
/// message, «_», without one). Drafts are neither checked nor counted; a check whose match has no value yet does not run.
/// </summary>
public sealed class RecordCheckDef
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Form { get; init; }
    public string? Where { get; init; }
    public IReadOnlyList<CheckMatchDef> Match { get; init; } = [];
    public int? Min { get; init; }
    public int? Max { get; init; }
    public string Message { get; init; } = "";
    public string? Field { get; init; }

    /// <summary>The most records the count may find: <see cref="Max"/>, or 0 when no limit is given.</summary>
    public int? Most => Max ?? (Min is null ? 0 : null);
}

/// <summary>
/// An external inquiry (<c>settings.inquiries</c>: Shahkar, the civil registry … through the bank's ESB): a call through a
/// named connection of the process module (<see cref="Raval.Core.Forms.IFormInquiries"/>) — <see cref="Method"/> to
/// <see cref="Path"/> under the connection's base URL, with <see cref="Body"/> for a POST — whose answer must satisfy
/// <see cref="OkIf"/> (an expression over <c>response</c> {status, headers, body} and the record's fields), or the save is
/// refused with <see cref="Message"/>. {{field}} in the path and body sends a field's value (<see cref="Sends"/>);
/// {{secret.name}} a secret value of the connection. A service that does not answer within <see cref="TimeoutSeconds"/>
/// (or fails) refuses the save unless <see cref="BlockOnError"/> is off. Every call is audited («record.inquiry»).
/// </summary>
public sealed class InquiryDef
{
    public const int DefaultTimeoutSeconds = 10;
    public const int MaxTimeoutSeconds = 30;

    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Connection { get; init; } = "";
    /// <summary>GET | POST</summary>
    public string Method { get; init; } = "GET";
    public string Path { get; init; } = "";
    public string? Body { get; init; }
    public string OkIf { get; init; } = "";
    public string Message { get; init; } = "";
    public string? Field { get; init; }
    public int TimeoutSeconds { get; init; } = DefaultTimeoutSeconds;
    public bool BlockOnError { get; init; } = true;
    /// <summary>The record's fields the request sends ({{field}} or {{field.part}} in its path and body), in order.</summary>
    public IReadOnlyList<string> Sends { get; init; } = [];

    /// <summary>{{…}} placeholders of a template (group 1: what is inside).</summary>
    public static readonly Regex PlaceholderRe = new(@"\{\{\s*(.+?)\s*\}\}", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    /// <summary>A placeholder that reads a value: a field, or a part of it (customer.value), or a secret of the connection.</summary>
    public static readonly Regex PathRe = new(@"^[A-Za-z_$][A-Za-z0-9_$]*(?:\.[A-Za-z_$][A-Za-z0-9_$]*)*$", RegexOptions.CultureInvariant);

    /// <summary>What the placeholders of the templates read: the first part of each path, in order (secret.x left out),
    /// and the placeholders that are no path (the linter refuses them: the request sends field values only).</summary>
    public static (List<string> Fields, List<string> Other) Placeholders(params string?[] templates)
    {
        var fields = new List<string>();
        var other = new List<string>();
        foreach (var t in templates)
        {
            if (string.IsNullOrEmpty(t)) continue;
            foreach (Match m in PlaceholderRe.Matches(t))
            {
                var inner = m.Groups[1].Value.Trim();
                if (!PathRe.IsMatch(inner)) { other.Add(inner); continue; }
                var head = inner.Split('.')[0];
                if (head != "secret" && !fields.Contains(head, StringComparer.Ordinal)) fields.Add(head);
            }
        }
        return (fields, other);
    }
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
    /// <summary>The workflow section (statuses and transitions of a status field), null when the form has none.</summary>
    public WorkflowDef? Workflow { get; }

    private ParsedSchema(JsonObject raw, List<FieldEntry> entries, FormSettingsDef settings)
    {
        Raw = raw;
        Entries = entries;
        var map = new Dictionary<string, FieldEntry>(StringComparer.Ordinal);
        foreach (var e in entries) map.TryAdd(e.Field.Key, e);
        ByKey = map;
        Settings = settings;
        Workflow = WorkflowDef.Parse(raw["workflow"] as JsonObject, Field);
    }

    public IEnumerable<FieldDef> Fields => Entries.Select(e => e.Field);
    public FieldDef? Field(string key) => ByKey.TryGetValue(key, out var e) ? e.Field : null;

    /// <summary>The columns of the chosen record that expressions read with lookupValue(field, 'column'), per lookup field:
    /// the server takes them with the lookup's value (as the person saving reads that record), the browser from /pick.</summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> LookupColumns { get; private set; } = new Dictionary<string, IReadOnlySet<string>>();

    /// <summary>Whether saving reads the record a lookup points to: it fills fields or expressions read its columns.</summary>
    public bool ReadsSource(FieldDef f) =>
        f.Type == "lookup" && f.OptionsSource is not null && ((f.Fill is { Count: > 0 } && !f.Multiple) || LookupColumns.ContainsKey(f.Key));

    /// <summary>The fields a lookup fills (those whose <see cref="FieldDef.FilledBy"/> it is).</summary>
    public IEnumerable<FieldDef> FilledBy(FieldDef lookup) => Fields.Where(t => t.FilledBy == lookup.Key);

    /// <summary>lookupValue(field, 'column') with a literal column, as written in an expression.</summary>
    public static readonly Regex LookupValueRe = new(@"\blookupValue\s*\(\s*([A-Za-z_$][\w$]*)\s*,\s*(?:'([^'\\]*)'|""([^""\\]*)"")\s*\)", RegexOptions.CultureInvariant);

    /// <summary>The properties of a component that hold expressions (their lookupValue calls are read).</summary>
    private static bool IsExpressionKey(string key) =>
        key is "calc" or "expr" or "default" || key.EndsWith("If", StringComparison.Ordinal) || key.EndsWith("Expr", StringComparison.Ordinal);

    /// <summary>Every lookupValue(field, 'column') of the expressions of these components: field → columns.</summary>
    public static Dictionary<string, HashSet<string>> LookupValueCalls(JsonNode? components)
    {
        var calls = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        LookupCalls(components, calls, 0);
        return calls;
    }

    private static void LookupCalls(JsonNode? n, Dictionary<string, HashSet<string>> into, int depth)
    {
        if (depth > 40) return;
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                {
                    if (IsExpressionKey(k) && v is JsonValue jv && jv.GetValueKind() == JsonValueKind.String)
                        foreach (Match m in LookupValueRe.Matches(jv.GetValue<string>()))
                        {
                            var column = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
                            if (column.Length == 0) continue;
                            if (!into.TryGetValue(m.Groups[1].Value, out var set)) into[m.Groups[1].Value] = set = new HashSet<string>(StringComparer.Ordinal);
                            set.Add(column);
                        }
                    else LookupCalls(v, into, depth + 1);
                }
                break;
            case JsonArray a:
                foreach (var v in a) LookupCalls(v, into, depth + 1);
                break;
        }
    }

    private static readonly ConditionalWeakTable<JsonObject, ParsedSchema> Cache = new();

    /// <summary>Parses (cached per JsonObject instance — callers must not mutate a schema after parsing it).</summary>
    public static ParsedSchema Parse(JsonObject schema)
    {
        if (Cache.TryGetValue(schema, out var hit)) return hit;
        var entries = new List<FieldEntry>();
        Walk(schema["components"] as JsonArray, [], entries, 0);
        var parsed = new ParsedSchema(schema, entries, ParseSettings(schema["settings"] as JsonObject));
        // a field one lookup fills is derived (the first lookup naming it; the linter refuses a second)
        foreach (var lookup in parsed.Fields.Where(f => f.Type == "lookup" && !f.Multiple && f.Fill is { Count: > 0 }))
            foreach (var target in lookup.Fill!.Keys)
                if (parsed.Field(target) is { FilledBy: null } t && t != lookup && FieldTypes.Fillable(t.Type)) t.FilledBy = lookup.Key;
        var calls = LookupValueCalls(schema["components"]);
        parsed.LookupColumns = calls.Where(x => parsed.Field(x.Key)?.Type == "lookup")
            .ToDictionary(x => x.Key, x => (IReadOnlySet<string>)x.Value, StringComparer.Ordinal);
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
            UniqueWith = c["uniqueWith"] is JsonArray uw
                ? uw.Select(J.Text).OfType<string>().Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList()
                : null,
            UniqueWhere = c["uniqueWhere"] is JsonObject uwc && !Condition.IsEmpty(uwc) ? uwc.DeepClone() : null,
            UniqueMessage = J.Str(c, "uniqueMessage") is { } um && !string.IsNullOrWhiteSpace(um) ? um.Trim() : null,
            Indexed = J.Bool(c, "indexed"),
            Responsible = J.Bool(c, "responsible"),
            Content = J.Str(c, "content"),
            Width = J.Int(c, "width"),
            Accept = J.Str(c, "accept"),
            MaxSizeMb = J.Num(c, "maxSizeMb"),
            Multiple = type == "lookup" && J.Bool(c, "multiple"),
            Fill = type == "lookup" && c["fill"] is JsonObject fill
                ? fill.Where(x => J.Text(x.Value) is { Length: > 0 }).ToDictionary(x => x.Key, x => J.Text(x.Value)!, StringComparer.Ordinal)
                : null,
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
            Checks = s["checks"] is JsonArray checks ? checks.OfType<JsonObject>().Select(ParseCheck).ToList() : [],
            Inquiries = s["inquiries"] is JsonArray inquiries ? inquiries.OfType<JsonObject>().Select(ParseInquiry).ToList() : [],
            UpgradeDrafts = upgrade is null || !upgrade.ContainsKey("drafts") || J.Bool(upgrade, "drafts"),
            UpgradeEdits = upgrade?["edits"] is JsonValue ? J.Bool(upgrade, "edits") : null,
        };
    }

    private static string? Given(JsonObject o, string key) => J.Str(o, key) is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    private static RecordCheckDef ParseCheck(JsonObject c) => new()
    {
        Key = Given(c, "key") ?? "",
        Label = Given(c, "label") ?? Given(c, "key") ?? "",
        Form = Given(c, "form"),
        Where = Given(c, "where"),
        Match = c["match"] is JsonArray m
            ? m.OfType<JsonObject>().Select(x => new CheckMatchDef(Given(x, "field") ?? "", Given(x, "value") ?? "")).ToList()
            : [],
        // whole records, as a count is compared with them: «at least 0.5» is at least one, «at most 2.5» at most two
        Min = J.Whole(c, "min", Math.Ceiling),
        Max = J.Whole(c, "max", Math.Floor),
        Message = Given(c, "message") ?? "",
        Field = Given(c, "field"),
    };

    private static InquiryDef ParseInquiry(JsonObject c)
    {
        var path = J.Str(c, "path") ?? "";
        var method = (Given(c, "method") ?? "GET").ToUpperInvariant() is "POST" ? "POST" : "GET";
        var body = method == "POST" ? Given(c, "body") : null;
        return new InquiryDef
        {
            Key = Given(c, "key") ?? "",
            Label = Given(c, "label") ?? Given(c, "key") ?? "",
            Connection = Given(c, "connection") ?? "",
            Method = method,
            Path = path.Trim(),
            Body = body,
            OkIf = Given(c, "okIf") ?? "",
            Message = Given(c, "message") ?? "",
            Field = Given(c, "field"),
            TimeoutSeconds = Math.Clamp(J.Int(c, "timeoutSeconds") ?? InquiryDef.DefaultTimeoutSeconds, 1, InquiryDef.MaxTimeoutSeconds),
            BlockOnError = J.Str(c, "onError") != "allow",
            Sends = InquiryDef.Placeholders(path, body).Fields,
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
        // when the record's workflow status last entered the «انجام‌شده» category (none while it is outside it)
        new("$resolvedAt", "تاریخ انجام", "r.resolved_at", FieldKind.Date, "datetime"),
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
