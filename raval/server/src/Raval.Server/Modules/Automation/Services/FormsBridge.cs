using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Automation.Model;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// What automation needs from the forms module besides <see cref="Raval.Core.Forms.IFormRecords"/> (which does every
/// record write): forms and schemas, the record row, and the forms module's own record security — the same SQL
/// predicate the records page uses — so a rule never decides differently from the list a person sees. Everything
/// that reaches into the forms module lives in this one file.
/// </summary>
public sealed class FormsBridge(Db db, FormStore forms, RecordSecurity security, Collaboration collab)
{
    public const string SecurableJoin = RecordSecurity.Join;

    public Task<FormRow?> Form(Guid id, CancellationToken ct, NpgsqlTransaction? tx = null) => forms.Get(id, ct, tx);

    public Task<FormRow?> FormByKey(string key, CancellationToken ct) => forms.GetByKey(key, ct);

    /// <summary>The current published schema (the draft when never published).</summary>
    public async Task<ParsedSchema> Current(FormRow form, CancellationToken ct) => (await forms.Current(form, ct)).Parsed;

    public async Task<ParsedSchema?> Version(Guid formId, int version, CancellationToken ct, NpgsqlTransaction? tx = null) =>
        (await forms.Version(formId, version, ct, tx))?.Parsed;

    /// <summary>The names people know these fields by: the label of the form's current version, else of the newest other
    /// published version that has the field (one removed since), else the key — the same whichever record's version is at
    /// hand. Older versions are read only for fields the current one lacks (versions never change: cached).</summary>
    public async Task<Dictionary<string, string>> Labels(FormRow form, ParsedSchema current, IEnumerable<string> keys, CancellationToken ct)
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        static string Name(FieldDef f, string key) => string.IsNullOrWhiteSpace(f.Label) ? key : f.Label;
        foreach (var k in keys) labels[k] = current.Field(k) is { } f ? Name(f, k) : k;
        var wanted = labels.Keys.Where(k => current.Field(k) is null).ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0) return labels;
        var versions = await db.Query<int>("select version from forms.form_versions where form_id = @id order by version desc", new { id = form.Id }, ct);
        foreach (var v in versions)
        {
            if (v == form.CurrentVersion || await forms.Version(form.Id, v, ct) is not { } version) continue;
            foreach (var k in wanted.ToList())
                if (version.Parsed.Field(k) is { } f)
                {
                    labels[k] = Name(f, k);
                    wanted.Remove(k);
                }
            if (wanted.Count == 0) break;
        }
        return labels;
    }

    public async Task<RecordRow?> Record(Guid id, NpgsqlTransaction? tx, bool lockRow, CancellationToken ct)
    {
        var sql = $"select {RecordStore.Cols} from forms.records r where r.id = @id{(lockRow ? " for update" : "")}";
        return tx is not null
            ? await tx.Connection!.QueryFirstOrDefaultAsync<RecordRow>(tx.Cmd(sql, new { id }, ct))
            : await db.One<RecordRow>(sql, new { id }, ct);
    }

    /// <summary>Whether the person holds <paramref name="perm"/> on the record (the records page's own predicate).</summary>
    public Task<bool> Can(UserContext who, FormRow form, ParsedSchema current, Guid recordId, Perm perm, NpgsqlTransaction? tx, CancellationToken ct) =>
        security.Can(who, form, current, recordId, perm, tx, ct);

    /// <summary>Whether the person may edit the record, as the record page decides it (permissions.edit): EditItems on it,
    /// and for a record attached to a process case also ManageLists (such records are edited from the kartable) —
    /// <see cref="RecordSecurity.CanEdit"/>.</summary>
    public Task<bool> CanEdit(UserContext who, FormRow form, ParsedSchema current, RecordRow row, NpgsqlTransaction? tx, CancellationToken ct) =>
        security.CanEdit(who, form, current, row, tx, ct);

    /// <summary>Whether the person may comment on the record, as the record page decides it (permissions.comment): owning it
    /// (<paramref name="ownerId"/>: the owner as the run left it), or Comment on it with the row filters of the assignments
    /// that grant it (inside <paramref name="tx"/>, on the record as the run left it).</summary>
    public Task<bool> CanComment(UserContext who, FormRow form, ParsedSchema current, Guid recordId, Guid? ownerId, NpgsqlTransaction? tx, CancellationToken ct) =>
        security.CanComment(who, form, current, recordId, ownerId, tx, ct);

    /// <summary>A record is readable: ViewItems while it exists, DeleteItems once it is in the recycle bin (as the records page).</summary>
    public Task<bool> CanRead(UserContext who, FormRow form, ParsedSchema current, RecordRow row, NpgsqlTransaction? tx, CancellationToken ct) =>
        security.Can(who, form, current, row.Id, row.DeletedAt is null ? Perm.ViewItems : Perm.DeleteItems, tx, ct);

    /// <summary>SQL boolean over r (forms.records) joined with <see cref="SecurableJoin"/>.</summary>
    public Task<string> Predicate(UserContext who, FormRow form, ParsedSchema current, Perm perm, DynamicParameters args, CancellationToken ct) =>
        security.Predicate(who, form, current, perm, args, ct);

    public Task<Perm> RecordPerms(UserContext who, FormRow form, Guid? recordSecurableId, CancellationToken ct) =>
        security.RecordPerms(who, form, recordSecurableId, ct);

    /// <summary>The record's watchers who can read it, as far as the identity may know them (the forms module's
    /// collaboration; inside the run's transaction).</summary>
    public Task<List<(Guid Id, string Name)>> Watchers(NpgsqlTransaction tx, UserContext who, FormRow form, Guid recordId, CancellationToken ct) =>
        collab.ReadableWatchers(tx, who, form, recordId, ct);

    public Task<Dictionary<string, string>> FieldAccess(UserContext who, ParsedSchema schema, CancellationToken ct) =>
        security.FieldAccess(who, schema, ct);

    /// <summary>Field access on a record of version <paramref name="schema"/>: that version's rules and the current one's
    /// (a field hidden later is hidden on old records too), as the record page applies them.</summary>
    public Task<Dictionary<string, string>> FieldAccess(UserContext who, ParsedSchema schema, ParsedSchema current, CancellationToken ct) =>
        security.FieldAccess(who, schema, current, ct);

    /// <summary>What the person may not read on the records of some older versions of the form only (hidden for them there,
    /// or sensitive without ViewSensitive), as the records list applies it.</summary>
    public Task<VersionGuard> Guard(UserContext who, FormRow form, ParsedSchema current, bool canSensitive, CancellationToken ct) =>
        security.Guard(who, form, current, canSensitive, ct);

    /// <summary>SQL of a field or system column for conditions (null: unknown, or sensitive when not allowed); without
    /// <paramref name="allowSensitive"/> a grid's rows are read without its sensitive cells and <paramref name="secretCells"/>.</summary>
    public static (string Sql, FieldKind Kind)? Resolve(ParsedSchema schema, string name, bool allowSensitive, IEnumerable<string>? secretCells = null) =>
        RecordSecurity.Resolve(schema, name, allowSensitive, secretCells);

    private static readonly ParsedSchema NoFields = ParsedSchema.Parse(new JsonObject());

    /// <summary>The fields RQL may name (the records list's own list): the form's current fields and the record's system
    /// columns — only the system columns for a rule of every form (<paramref name="schema"/> null). Hidden fields and,
    /// without ViewSensitive, sensitive ones are known but may not be filtered on.</summary>
    public static List<RqlField> RqlFields(ParsedSchema? schema, bool canSensitive, IReadOnlySet<string> hidden) =>
        RecordQuery.RqlFields(schema ?? NoFields, canSensitive, hidden);

    public static JsonNode Mask(FieldDef f, JsonNode? v) => RecordSecurity.Mask(f, v);

    public static bool Empty(JsonNode? v) => FormValidator.Empty(v);

    public static JsonNode? Normalize(FieldDef f, JsonNode? v) => ValueNormalizer.Normalize(f, v);

    public static bool IsIsoDate(string s) => FormValidator.IsIsoDate(s);

    public static bool IsIsoDateTime(string s) => FormValidator.IsIsoDateTime(s);

    public static string StatusLabel(string status) => SystemFields.StatusLabels.GetValueOrDefault(status, status);

    public static bool IsSystemField(string key) => SystemFields.ByKey.ContainsKey(key);

    public static string? SystemLabel(string key) => SystemFields.ByKey.TryGetValue(key, out var d) ? d.Label : null;

    /// <summary>A value as people read it: option labels, names, Jalali dates and times and numbers in Persian digits
    /// (like {{$today}} beside them).</summary>
    public static string Display(FieldDef f, JsonNode? v)
    {
        if (Empty(v)) return "";
        if (FieldTypes.Numeric.Contains(f.Type) && ConditionEvaluator.Num(v) is { } n)
            return PersianText.FormatNumber(n, n == decimal.Truncate(n) ? 0 : Math.Min(f.Decimals ?? 2, 6));
        if (f.Type is "date" or "datetime" or "time") return PersianText.ToPersianDigits(ValueText.Display(f, v));
        return ValueText.Display(f, v);
    }

    public static bool IsTextLike(FieldDef f) => FieldTypes.TextLike.Contains(f.Type) && f.Type is not ("date" or "datetime" or "time" or "select" or "radio" or "autonumber");
    public static bool IsComputed(FieldDef f) => FieldTypes.Computed.Contains(f.Type);
    public static bool IsFileOrGrid(FieldDef f) => FieldTypes.Files.Contains(f.Type) || f.Type == "grid";
    public static bool IsPrincipal(FieldDef f) => FieldTypes.Principals.Contains(f.Type);
    public static string TypeLabel(string type) => FieldTypes.Labels.GetValueOrDefault(type, type);

    /// <summary>A field as conditions read it — the same projection <see cref="RecordSecurity.FieldSql"/> uses in SQL
    /// (people/units by id, lookups by value, files by name), so a schedule's SQL and a run's check agree.</summary>
    public static JsonNode? ConditionValue(FieldDef f, JsonNode? v)
    {
        switch (f.Type)
        {
            case "user" or "group" or "orgUnit":
                return v is JsonObject o && Js.Str(o, "id") is { } id ? JsonValue.Create(id) : null;
            case "users":
                return v is JsonArray ua ? new JsonArray(ua.OfType<JsonObject>().Select(x => Js.Str(x, "id")).Where(x => x is not null).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
            case "files":
                return v is JsonArray fa ? new JsonArray(fa.OfType<JsonObject>().Select(x => Js.Str(x, "name")).Where(x => x is not null).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
            case "file" or "image" or "signature":
                return v is JsonObject fo && Js.Str(fo, "name") is { } name ? JsonValue.Create(name) : null;
            case "lookup":
                return v is JsonObject lo ? lo["value"]?.DeepClone() : v?.DeepClone();
            case "grid":
                return v is JsonArray rows ? new JsonArray(rows.Select(r => (JsonNode?)JsonValue.Create(r?.ToJsonString())).ToArray()) : null;
            default:
                // dates stay "yyyy-mm-dd": the evaluator reads them as Tehran midnight, as the SQL side does
                return v?.DeepClone();
        }
    }

    /// <summary>Conditions typed by people: Jalali dates of date fields (also previous.x) become the stored ISO form.</summary>
    public static JsonNode? NormalizeCondition(JsonNode? cond, Func<string, FieldDef?> field)
    {
        if (cond is not JsonObject o) return cond?.DeepClone();
        var copy = new JsonObject();
        foreach (var (k, v) in o)
        {
            if (k is "all" or "any" && v is JsonArray arr) copy[k] = new JsonArray(arr.Select(x => NormalizeCondition(x, field)).ToArray());
            else if (k == "not") copy[k] = NormalizeCondition(v, field);
            else copy[k] = v?.DeepClone();
        }
        var name = Js.Str(copy, "field");
        if (name is not null && name.StartsWith("previous.", StringComparison.Ordinal)) name = name["previous.".Length..];
        if (name is not null && field(name) is { Type: "date" } && copy["value"] is { } value)
            copy["value"] = value is JsonArray va ? new JsonArray(va.Select(JalaliToIso).ToArray()) : JalaliToIso(value);
        return copy;
    }

    private static JsonNode? JalaliToIso(JsonNode? x)
    {
        // a Jalali day (ConditionEvaluator.JalaliDate) is the date fields store for it; a Jalali time stays the instant it is,
        // as row filters, reports and gateways read the same condition unnormalised
        if (x is not JsonValue || Js.Text(x) is not { } s) return x?.DeepClone();
        if (Raval.Core.Conditions.ConditionEvaluator.JalaliDate(s) is { End: not null } day)
            return JsonValue.Create(Jalali.ToTehran(day.Start).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return x.DeepClone();
    }
}
