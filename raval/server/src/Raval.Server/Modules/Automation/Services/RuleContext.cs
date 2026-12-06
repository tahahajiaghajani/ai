using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Automation.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// One record as a rule sees it, as its run-as identity: fields hidden for that identity and sensitive fields it may
/// not view are absent from conditions, expressions and mappings (sensitive cells of a grid are masked, or left out
/// of conditions as the SQL side reads them); templates (texts people read) always show sensitive values masked and
/// never show fields hidden from anyone. A field is sensitive, or hidden from some people, when it is so in the
/// record's version or in the current one — the forms module masks and hides it on old records the same way. The
/// working copy <see cref="Data"/> follows the run's own setField actions, so later actions see them;
/// <c>previous.x</c> is the value before the event.
/// </summary>
public sealed partial class RuleContext
{
    public required RuleRow Rule { get; init; }
    public required FormRow Form { get; init; }
    /// <summary>The schema of the record's version.</summary>
    public required ParsedSchema Schema { get; init; }
    /// <summary>The form's current schema (row filters and new fields).</summary>
    public required ParsedSchema Current { get; init; }
    public required RecordRow Record { get; init; }
    public required JsonObject Data { get; set; }
    /// <summary>The record's data when the run started.</summary>
    public required JsonObject Original { get; init; }
    public required UserContext Who { get; init; }
    public required bool CanViewSensitive { get; init; }
    public required IReadOnlyDictionary<string, string> FieldAccess { get; init; }
    public required ConditionContext Principal { get; init; }
    /// <summary>The history event's changes {field: {from, to}} (record.created/updated/status).</summary>
    public JsonObject? Changes { get; init; }
    public Guid? ActorId { get; init; }
    public string? CommentBody { get; init; }
    public string? PublicUrl { get; init; }
    /// <summary>Display names of the people and units the record refers to ($owner, $actor, $orgUnit …).</summary>
    public Dictionary<Guid, string> Names { get; init; } = [];

    /// <summary>Current status and owner (the run's own setField/setOwner actions change them).</summary>
    public string Status { get; set; } = "submitted";
    public Guid? OwnerId { get; set; }
    public int RecordVersion { get; set; }

    public string Link => $"/forms/{Form.Id}/records/{Record.Id}";
    public string FullLink => string.IsNullOrWhiteSpace(PublicUrl) ? Link : PublicUrl.TrimEnd('/') + Link;

    public FieldDef? Field(string key) => Schema.Field(key) ?? Current.Field(key);

    /// <summary>The labels people know the rule's fields by — in the form's current version, else in the newest version
    /// that had the field (<see cref="FormsBridge.Labels"/>) — so the problems a run records for the whole rule name its
    /// fields alike whichever record the run was for: runs of many records end in any order, and the rules list keeps
    /// the last one's.</summary>
    public IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary>A field as a problem of the rule names it (<see cref="Labels"/>; without them — a dry run, about its one
    /// record — as the record's version or the current one labels it, else its key).</summary>
    public string LabelOf(string key) => Labels.TryGetValue(key, out var l) ? l : Field(key)?.Label is { Length: > 0 } own ? own : key;

    /// <summary>The definition that makes the field sensitive — of the record's version or of the current one (null: not sensitive).</summary>
    public FieldDef? SensitiveDef(string key) =>
        Schema.Field(key) is { Sensitive: true } f ? f : Current.Field(key) is { Sensitive: true } cf ? cf : null;

    public bool Sensitive(string key) => SensitiveDef(key) is not null;

    /// <summary>Hidden from some people (field access) in the record's version or in the current one.</summary>
    public bool HiddenForSome(string key) => Schema.Field(key)?.Access?.HiddenFor.Count > 0 || Current.Field(key)?.Access?.HiddenFor.Count > 0;

    /// <summary>Sensitive columns of a grid, in the record's version or in the current one.</summary>
    public List<FieldDef> SensitiveCells(string key) =>
        new[] { Schema.Field(key), Current.Field(key) }.Where(g => g?.Type == "grid").SelectMany(g => g!.Components ?? [])
            .Where(c => c.Sensitive).DistinctBy(c => c.Key).ToList();

    /// <summary>A field the identity may not read: hidden for it, or sensitive without ViewSensitive.</summary>
    public bool Invisible(FieldDef f) => (Sensitive(f.Key) && !CanViewSensitive) || FieldAccess.GetValueOrDefault(f.Key) == "hidden";

    /// <summary>Whether the identity may know that a field changed: not hidden from it (the record's history leaves such
    /// changes out; a sensitive field's change shows there, its values masked).</summary>
    public bool ChangeVisible(string key) => key == "$status" || FieldAccess.GetValueOrDefault(key) != "hidden";

    /// <summary>Keys of the event's changes the identity may know of.</summary>
    public IReadOnlyList<string> ChangedKeys => Changes?.Select(x => x.Key).Where(ChangeVisible).ToList() ?? [];

    /// <summary>The event's changes the identity may know of.</summary>
    public JsonObject? VisibleChanges => Changes is null ? null
        : new JsonObject(Changes.Where(x => ChangeVisible(x.Key)).Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone())));

    /// <summary>Whether the event cannot be the identity's business (it is not, when <see cref="TriggerOnHiddenField"/> or
    /// <see cref="OnlyHiddenChanges"/> says why).</summary>
    public string? TriggerHidden(TriggerDef t) => TriggerOnHiddenField(t) ?? OnlyHiddenChanges(t);

    /// <summary>
    /// A problem of the rule (null: none): its trigger watches a field the identity may not read — a status trigger on
    /// such a field (its from/to values would tell them) or an update trigger whose watched fields that changed are all
    /// hidden from it. Rules are refused such triggers when saved; this covers fields hidden or made sensitive since.
    /// Even a skipped run would tell (it exists only when the field changed so), so such runs are not kept.
    /// </summary>
    public string? TriggerOnHiddenField(TriggerDef t)
    {
        switch (t.Type)
        {
            case TriggerTypes.Status when t.StatusField != "$status":
                return Field(t.StatusField) is { } f && Invisible(f)
                    ? $"محرک قاعده روی فیلد «{LabelOf(t.StatusField)}» است که نویسندهٔ قاعده اجازهٔ دیدن آن را ندارد؛ قاعده اجرا نمی‌شود. محرک قاعده را اصلاح کنید."
                    : null;
            case TriggerTypes.Updated when t.Fields.Count > 0:
            {
                var keys = Changes?.Select(x => x.Key).Where(t.Fields.Contains).ToList() ?? [];
                // named: the watched fields whose changes are hidden from the identity — not those this event changed, so
                // the rule's problem does not depend on what one record's change touched (the rules list keeps the last
                // run's, and the runs of many records end in any order)
                return keys.Count > 0 && !keys.Any(ChangeVisible)
                    ? $"محرک قاعده تغییر {string.Join("، ", t.Fields.Where(k => !ChangeVisible(k)).Select(k => $"«{LabelOf(k)}»"))} را می‌پاید که نویسندهٔ قاعده اجازهٔ دیدن آن را ندارد؛ قاعده اجرا نمی‌شود. محرک قاعده را اصلاح کنید."
                    : null;
            }
            default:
                return null;
        }
    }

    /// <summary>An update of any field whose changes are all of fields hidden from the identity (null: not so): as it may
    /// know the record (its history shows such an update with no change), nothing changed.</summary>
    public string? OnlyHiddenChanges(TriggerDef t)
    {
        if (t.Type != TriggerTypes.Updated || t.Fields.Count > 0) return null;
        var keys = Changes?.Select(x => x.Key).Where(k => k != "$status").ToList() ?? [];
        return keys.Count > 0 && !keys.Any(ChangeVisible)
            ? "رکورد فقط در فیلدهایی تغییر کرد که نویسندهٔ قاعده اجازهٔ دیدن آن‌ها را ندارد؛ کاری انجام نشد."
            : null;
    }

    // ------------------------------------------------------------------------------------------ raw values

    /// <summary>A field's value as the identity may use it (null when invisible; a grid's sensitive cells masked without ViewSensitive).</summary>
    public JsonNode? Value(string key) => Field(key) is { } f && !Invisible(f) ? Readable(f, Data[key]) : null;

    /// <summary>The value before the event: the history's "from" for changed fields, the starting value otherwise.</summary>
    public JsonNode? Previous(string key)
    {
        if (key == "$status") return Changes?["$status"] is JsonObject s ? s["from"]?.DeepClone() : JsonValue.Create(Record.Status);
        if (Field(key) is not { } f || Invisible(f)) return null;
        return Readable(f, RawPrevious(key));
    }

    private JsonNode? RawPrevious(string key) => Changes?[key] is JsonObject ch ? ch["from"] : Original[key];

    /// <summary>A copy of a visible value; without ViewSensitive the sensitive cells of a grid are masked (as the record page shows them).</summary>
    private JsonNode? Readable(FieldDef f, JsonNode? v)
    {
        var copy = v?.DeepClone();
        if (CanViewSensitive || copy is not JsonArray rows || SensitiveCells(f.Key) is not { Count: > 0 } cells) return copy;
        foreach (var row in rows.OfType<JsonObject>())
            foreach (var c in cells)
                if (!FormsBridge.Empty(row[c.Key])) row[c.Key] = FormsBridge.Mask(c, row[c.Key]);
        return copy;
    }

    /// <summary>A visible value as conditions read it: without ViewSensitive a grid's sensitive cells are left out, as the SQL side reads the rows.</summary>
    private JsonNode? Conditional(FieldDef f, JsonNode? v)
    {
        if (CanViewSensitive || v is not JsonArray rows || SensitiveCells(f.Key) is not { Count: > 0 } cells) return FormsBridge.ConditionValue(f, v);
        var copy = (JsonArray)rows.DeepClone();
        foreach (var row in copy.OfType<JsonObject>())
            foreach (var c in cells) row.Remove(c.Key);
        return FormsBridge.ConditionValue(f, copy);
    }

    private static JsonNode? Str(string? s) => s is null ? null : JsonValue.Create(s);
    private static JsonNode? IdStr(Guid? g) => g is { } x ? JsonValue.Create(x.ToString()) : null;
    private static string Iso(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------------------------------ conditions

    /// <summary>A name in a condition: fields (as SQL projects them), system fields, previous.x, changed.x, $changed, $actor, $comment.</summary>
    public JsonNode? ConditionValue(string name)
    {
        if (name.StartsWith("previous.", StringComparison.Ordinal))
        {
            var key = name["previous.".Length..];
            if (key == "$status") return Previous(key);
            return Field(key) is { } pf && !Invisible(pf) ? Conditional(pf, RawPrevious(key)) : null;
        }
        if (name.StartsWith("changed.", StringComparison.Ordinal)) return JsonValue.Create(ChangedKeys.Contains(name["changed.".Length..]));
        switch (name)
        {
            case "$changed": return new JsonArray(ChangedKeys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
            case "$actor": return IdStr(ActorId);
            case "$comment": return Str(CommentBody);
            case "$number": return Str(Record.Number);
            case "$title": return Str(Record.Title);
            case "$status": return JsonValue.Create(Status);
            case "$createdAt": return JsonValue.Create(Iso(Record.CreatedAt));
            case "$updatedAt": return JsonValue.Create(Iso(Record.UpdatedAt));
            case "$createdBy": return IdStr(Record.CreatedBy);
            case "$owner": return IdStr(OwnerId);
            case "$orgUnit": return IdStr(Record.OrgUnitId);
            case "$updatedBy": return IdStr(Record.UpdatedBy);
        }
        return Field(name) is { } f && !Invisible(f) ? Conditional(f, Data[name]) : null;
    }

    /// <summary>Leaves over fields the identity may not read, or that the form no longer has, become "false" — as a
    /// schedule's SQL reads them (an unknown field is false there), so events and schedules decide alike.</summary>
    public JsonNode? Prepare(JsonNode? condition)
    {
        if (condition is null || Condition.IsEmpty(condition)) return null;
        return FormsBridge.NormalizeCondition(Hide(condition), Field);
    }

    private static readonly JsonObject False = new() { ["not"] = new JsonObject { ["all"] = new JsonArray() } };

    /// <summary>The field key a condition leaf reads (previous.x and changed.x read x; null: a system value or a reference).</summary>
    private static string? LeafKey(string name)
    {
        if (name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal)) return null;
        var key = name.StartsWith("previous.", StringComparison.Ordinal) ? name["previous.".Length..]
            : name.StartsWith("changed.", StringComparison.Ordinal) ? name["changed.".Length..] : name;
        return key.Length == 0 || key.StartsWith('$') ? null : key;
    }

    private JsonNode? Hide(JsonNode? c)
    {
        if (c is not JsonObject o) return c?.DeepClone();
        if (o["all"] is JsonArray all) return new JsonObject { ["all"] = new JsonArray(all.Select(Hide).ToArray()) };
        if (o["any"] is JsonArray any) return new JsonObject { ["any"] = new JsonArray(any.Select(Hide).ToArray()) };
        if (o.ContainsKey("not")) return new JsonObject { ["not"] = Hide(o["not"]) };
        if (LeafKey(Js.Str(o, "field") ?? "") is not { } key) return o.DeepClone();
        if (Current.Field(key) is null) return False.DeepClone(); // removed from the form since the rule was saved
        return Field(key) is { } f && Invisible(f) ? False.DeepClone() : o.DeepClone();
    }

    /// <summary>The field keys the condition's leaves read, in their order.</summary>
    private static IEnumerable<string> ConditionKeys(JsonNode? c)
    {
        if (c is not JsonObject o) return [];
        if (o["all"] is JsonArray all) return all.SelectMany(ConditionKeys);
        if (o["any"] is JsonArray any) return any.SelectMany(ConditionKeys);
        if (o.ContainsKey("not")) return ConditionKeys(o["not"]);
        return LeafKey(Js.Str(o, "field") ?? "") is { } key ? [key] : [];
    }

    /// <summary>The form fields a rule names: its condition's leaves and its trigger's fields.</summary>
    public static HashSet<string> FieldKeys(JsonNode? condition, TriggerDef trigger)
    {
        var keys = new HashSet<string>(ConditionKeys(condition), StringComparer.Ordinal);
        if (trigger.StatusField != "$status") keys.Add(trigger.StatusField);
        keys.UnionWith(trigger.Fields);
        return keys;
    }

    /// <summary>The rule-level warning when the condition names fields the form (its current version) no longer has —
    /// their leaves are false — or null. <paramref name="label"/> names a field (null: by its key): a run passes the labels
    /// the form's versions give (<see cref="Labels"/>), never the record's own version's, so every run of the rule warns
    /// alike.</summary>
    public static string? MissingFieldsWarning(JsonNode? condition, ParsedSchema current, Func<string, string?> label)
    {
        var missing = ConditionKeys(condition).Where(k => current.Field(k) is null).Distinct(StringComparer.Ordinal).ToList();
        return missing.Count == 0 ? null
            : $"شرط قاعده از {string.Join("، ", missing.Select(k => $"«{label(k) ?? k}»"))} استفاده می‌کند که دیگر در فرم نیست؛ آن بخش از شرط هرگز برقرار نیست. شرط قاعده را اصلاح کنید.";
    }

    public bool Matches(JsonNode? condition) =>
        Prepare(condition) is not { } prepared || ConditionEvaluator.Evaluate(prepared, ConditionValue, Principal);

    // ------------------------------------------------------------------------------------------ expressions and sources

    /// <summary>Variables of setField/mapping expressions: fields by key, $number $title $status $createdAt, previous, changed.</summary>
    public Dictionary<string, JsonNode?> Variables()
    {
        var d = new Dictionary<string, JsonNode?>();
        var previous = new JsonObject();
        foreach (var f in Schema.Fields.Concat(Current.Fields).DistinctBy(f => f.Key))
        {
            if (!JsonVars.IsIdentifier(f.Key)) continue;
            d[f.Key] = Value(f.Key);
            previous[f.Key] = Previous(f.Key);
        }
        d["$number"] = Str(Record.Number);
        d["$title"] = Str(Record.Title);
        d["$status"] = JsonValue.Create(Status);
        d["$createdAt"] = JsonValue.Create(Iso(Record.CreatedAt));
        d["$actor"] = IdStr(ActorId);
        d["previous"] = previous;
        d["changed"] = new JsonArray(ChangedKeys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray());
        return d;
    }

    public static readonly string[] SystemSources =
        ["$number", "$title", "$status", "$createdAt", "$updatedAt", "$today", "$now", "$actor", "$owner", "$createdBy", "$updatedBy", "$orgUnit", "$link", "$form", "$id"];

    /// <summary>The value a mapping or setField copies from (field keys, previous.x and the system sources).</summary>
    public JsonNode? Source(string source)
    {
        if (source.StartsWith("previous.", StringComparison.Ordinal)) return Previous(source["previous.".Length..]);
        return source switch
        {
            "$number" => Str(Record.Number),
            "$title" => Str(Record.Title),
            "$status" => JsonValue.Create(Status),
            "$createdAt" => JsonValue.Create(Iso(Record.CreatedAt)),
            "$updatedAt" => JsonValue.Create(Iso(Record.UpdatedAt)),
            "$today" => JsonValue.Create(Jalali.ToTehran(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            "$now" => JsonValue.Create(Iso(DateTime.UtcNow)),
            "$actor" => PrincipalRef("user", ActorId),
            "$owner" => PrincipalRef("user", OwnerId),
            "$createdBy" => PrincipalRef("user", Record.CreatedBy),
            "$updatedBy" => PrincipalRef("user", Record.UpdatedBy),
            "$orgUnit" => PrincipalRef("org_unit", Record.OrgUnitId),
            "$link" => JsonValue.Create(FullLink),
            "$form" => JsonValue.Create(Form.Title),
            "$id" => JsonValue.Create(Record.Id.ToString()),
            _ => Value(source),
        };
    }

    private JsonNode? PrincipalRef(string type, Guid? id) =>
        id is { } g ? new JsonObject { ["type"] = type, ["id"] = g.ToString(), ["name"] = Names.GetValueOrDefault(g) ?? "" } : null;

    /// <summary>Fits a value to the target field's type: people and lookups become text for text fields, one person a list for "users".</summary>
    public static JsonNode? Coerce(FieldDef target, JsonNode? v)
    {
        if (v is null) return null;
        if (FormsBridge.IsTextLike(target) && v is JsonObject or JsonArray) return JsonValue.Create(TextOf(v));
        switch (target.Type)
        {
            case "user" when Js.Id(v) is { } u && v is not JsonObject: return new JsonObject { ["type"] = "user", ["id"] = u.ToString() };
            case "group" when Js.Id(v) is { } g && v is not JsonObject: return new JsonObject { ["type"] = "group", ["id"] = g.ToString() };
            case "orgUnit" when Js.Id(v) is { } o && v is not JsonObject: return new JsonObject { ["type"] = "org_unit", ["id"] = o.ToString() };
            case "users" when v is JsonObject one: return new JsonArray(one.DeepClone());
            case "select" or "radio" when v is JsonObject lo && lo["value"] is { } val: return val.DeepClone();
        }
        return v.DeepClone();
    }

    private static string TextOf(JsonNode v) => v switch
    {
        JsonArray a => string.Join("، ", a.Select(x => x is null ? "" : TextOf(x)).Where(s => s.Length > 0)),
        JsonObject o => Js.Str(o, "name") ?? Js.Str(o, "label") ?? Js.Text(o["value"]) ?? "",
        _ => Js.Text(v) ?? "",
    };

    // ------------------------------------------------------------------------------------------ templates

    [GeneratedRegex(@"\{\{\s*([^{}]+?)\s*\}\}")]
    public static partial Regex Placeholder();

    public static readonly string[] SystemPlaceholders =
        ["$number", "$title", "$status", "$form", "$link", "$rule", "$actor", "$owner", "$createdBy", "$createdAt", "$updatedAt", "$today", "$now", "$comment", "$changed"];

    /// <summary>Renders {{field}} {{previous.field}} {{$number}} … for people: sensitive values masked, fields hidden from
    /// anyone left out, numbers and dates in Persian digits. <paramref name="reading"/>: a text only read (a notification,
    /// a comment) — record numbers and masked values are isolated left-to-right there (LRI … PDI), or the bidi algorithm
    /// lays «1405-00001» out as «00001-1405» and «••••5678» as «5678••••» after Persian words; values written into
    /// records and business keys stay plain.</summary>
    public string Render(string? template, int max = 4000, bool reading = false)
    {
        if (string.IsNullOrEmpty(template)) return "";
        var s = Placeholder().Replace(template, m => Text(m.Groups[1].Value.Trim(), reading));
        s = s.Trim();
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>A Latin run isolated left-to-right inside Persian text.</summary>
    private static string Ltr(string s, bool reading) => reading && s.Length > 0 ? "\u2066" + s + "\u2069" : s;

    private string Text(string p, bool reading)
    {
        if (p.StartsWith("previous.", StringComparison.Ordinal))
        {
            var key = p["previous.".Length..];
            return key == "$status" ? FormsBridge.StatusLabel(Js.Text(Previous(key)) ?? "") : Display(key, Changes?[key] is JsonObject ch ? ch["from"] : Original[key], reading);
        }
        return p switch
        {
            "$number" => Ltr(Record.Number ?? "", reading),
            "$title" => Record.Title ?? "",
            "$status" => FormsBridge.StatusLabel(Status),
            "$form" => Form.Title,
            "$link" => FullLink,
            "$rule" => Rule.Name,
            "$actor" => Name(ActorId),
            "$owner" => Name(OwnerId),
            "$createdBy" => Name(Record.CreatedBy),
            "$createdAt" => Jalali.Format(Record.CreatedAt, withTime: true, persianDigits: true),
            "$updatedAt" => Jalali.Format(Record.UpdatedAt, withTime: true, persianDigits: true),
            "$today" => Jalali.Format(DateTime.UtcNow, persianDigits: true),
            "$now" => Jalali.Format(DateTime.UtcNow, withTime: true, persianDigits: true),
            "$comment" => CommentBody is { Length: > 500 } c ? c[..500] + "…" : CommentBody ?? "",
            // a text people read: fields hidden from anyone are left out, as their values are
            "$changed" => string.Join("، ", ChangedKeys.Where(k => k == "$status" || !HiddenForSome(k)).Select(k => k == "$status" ? "وضعیت" : Field(k)?.Label ?? k)),
            _ => Display(p, Data[p], reading),
        };
    }

    private string Name(Guid? id) => id is { } g ? Names.GetValueOrDefault(g) ?? "" : "";

    /// <summary>A value as the identity itself may see it (dry-run previews): masked without ViewSensitive, nothing when hidden.</summary>
    public string Show(FieldDef f, JsonNode? v)
    {
        if (FormsBridge.Empty(v) || FieldAccess.GetValueOrDefault(f.Key) == "hidden") return "";
        if (!CanViewSensitive && SensitiveDef(f.Key) is { } sf) return Js.Text(FormsBridge.Mask(sf, v)) ?? "";
        return FormsBridge.Display(f, v);
    }

    private string Display(string key, JsonNode? v, bool reading)
    {
        if (Field(key) is not { } f || HiddenForSome(key) || FormsBridge.Empty(v)) return "";
        if (SensitiveDef(key) is { } sf) return Ltr(Js.Text(FormsBridge.Mask(sf, v)) ?? "", reading);
        if (Invisible(f)) return Ltr(Js.Text(FormsBridge.Mask(f, v)) ?? "", reading);
        return FormsBridge.Display(f, v);
    }

    /// <summary>Placeholders a template uses that this form does not know (rule validation).</summary>
    public static List<string> UnknownPlaceholders(string? template, Func<string, bool> fieldExists)
    {
        var unknown = new List<string>();
        if (string.IsNullOrEmpty(template)) return unknown;
        foreach (Match m in Placeholder().Matches(template))
        {
            var p = m.Groups[1].Value.Trim();
            var key = p.StartsWith("previous.", StringComparison.Ordinal) ? p["previous.".Length..] : p;
            var known = key.StartsWith('$') ? SystemPlaceholders.Contains(key) && (p == key || key == "$status") : fieldExists(key);
            if (!known && !unknown.Contains(p)) unknown.Add(p);
        }
        return unknown;
    }
}
