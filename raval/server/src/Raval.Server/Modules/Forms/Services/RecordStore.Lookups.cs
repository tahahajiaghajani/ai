using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// A record a lookup points to, as the person choosing it may read it: its value, label and id, the columns expressions
/// read with lookupValue (<see cref="Fields"/>: never a sensitive one, nor one hidden from anyone) and the values it fills
/// (<see cref="Fill"/>, target key → value; a value the person reads masked is <see cref="Withheld"/>, left empty — a mask is
/// never stored as a value — and a sensitive one fills only a sensitive field).
/// </summary>
public sealed record LookupPick(string Value, string Label, Guid RecordId, JsonObject Fields, IReadOnlyDictionary<string, JsonNode?> Fill, IReadOnlyList<string> Withheld)
{
    /// <summary>The lookup's value: {value, label, recordId} and the columns expressions read (when it has some).</summary>
    public JsonObject Ref()
    {
        var o = new JsonObject { ["value"] = Value, ["label"] = Label, ["recordId"] = RecordId.ToString() };
        if (Fields.Count > 0) o["fields"] = Fields.DeepClone();
        return o;
    }

    public JsonObject Json() => new()
    {
        ["value"] = Value,
        ["label"] = Label,
        ["recordId"] = RecordId.ToString(),
        ["fields"] = Fields.DeepClone(),
        ["fill"] = new JsonObject(Fill.Select(x => KeyValuePair.Create(x.Key, x.Value?.DeepClone()))),
        ["withheld"] = new JsonArray(Withheld.Select(x => (JsonNode?)x).ToArray()),
    };
}

public sealed partial class RecordStore
{
    private sealed class SourceRow
    {
        public Guid Id { get; set; }
        public int FormVersion { get; set; }
        public Guid? SecurableId { get; set; }
        public JsonObject Data { get; set; } = new();
    }

    /// <summary>Whether a field of the source form is hidden from some people (field access): its value is never copied
    /// into another form, whose readers its rules do not reach.</summary>
    private static bool HiddenFromSome(FieldDef? f) => f?.Access is { HiddenFor.Count: > 0 };

    /// <summary>
    /// The records <paramref name="values"/> name in the source of lookup <paramref name="lookup"/> (of <paramref name="schema"/>),
    /// read as <paramref name="who"/> may read them — the options they may choose from (<see cref="SourceOptions"/>), each
    /// record's own version, permissions and field access (<see cref="RecordSecurity.ForReader"/>, as on its page). A value
    /// not among them is left out.
    /// </summary>
    public async Task<List<LookupPick>> ReadSource(NpgsqlTransaction? tx, UserContext who, FieldDef lookup, ParsedSchema schema,
        IReadOnlyList<string> values, string? dependsValue, CancellationToken ct)
    {
        var src = lookup.OptionsSource!;
        var options = await SourceOptions(tx?.Connection, tx, who, src, values, dependsValue, null, 0, ct);
        if (options is null || options.Count == 0) return [];
        var form = await forms.GetByKey(src.FormKey, ct);
        if (form is null) return [];
        var current = (await forms.Current(form, ct)).Parsed;
        var ids = options.Select(o => o.RecordId).Distinct().ToArray();
        const string sql = "select id, form_version, securable_id, data from forms.records where id = any(@ids) and deleted_at is null";
        var rows = (tx is not null
            ? await tx.Connection!.QueryAsync<SourceRow>(tx.Cmd(sql, new { ids }, ct))
            : await db.Query<SourceRow>(sql, new { ids }, ct)).ToDictionary(r => r.Id);
        var columns = schema.LookupColumns.GetValueOrDefault(lookup.Key) ?? new HashSet<string>();
        var targets = lookup.Multiple ? [] : schema.FilledBy(lookup).ToList();
        var picks = new List<LookupPick>();
        foreach (var option in options)
        {
            if (!rows.TryGetValue(option.RecordId, out var row)) continue;
            var version = (await forms.Version(form.Id, row.FormVersion, ct, tx))?.Parsed ?? current;
            var canSensitive = who.IsSystem;
            IReadOnlyDictionary<string, string> fieldAccess = new Dictionary<string, string>();
            if (!who.IsSystem)
            {
                canSensitive = (await security.RecordPerms(who, form, row.SecurableId, ct)).Has(Perm.ViewSensitive);
                fieldAccess = await security.FieldAccess(who, version, current, ct);
            }
            var masked = new List<string>();
            var shown = RecordSecurity.ForReader(row.Data, version, current, canSensitive, fieldAccess, masked);
            // what the person reads of a column: absent when hidden from them (or from anyone), masked when sensitive for them
            (bool Present, bool Sensitive, bool Masked, FieldDef? Def, JsonNode? Value) Column(string key)
            {
                var def = version.Field(key);
                if (def is null || HiddenFromSome(def) || HiddenFromSome(current.Field(key)) || !shown.TryGetPropertyValue(key, out var v)) return (false, false, false, def, null);
                return (true, RecordSecurity.SensitiveDef(def, current.Field(key)) is not null, masked.Contains(key), def, v);
            }
            var fields = new JsonObject();
            foreach (var key in columns)
            {
                var c = Column(key);
                if (c.Present && !c.Sensitive && !c.Masked) fields[key] = c.Value?.DeepClone();
            }
            var fill = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
            var withheld = new List<string>();
            foreach (var target in targets)
            {
                var c = Column(lookup.Fill![target.Key]);
                if (!c.Present) { fill[target.Key] = null; continue; }
                // a value the person reads masked is not theirs to copy; a sensitive one stays in sensitive fields only
                if (c.Masked || (c.Sensitive && !target.Sensitive)) { fill[target.Key] = null; withheld.Add(target.Key); continue; }
                fill[target.Key] = FillValue(c.Def!, target, c.Value);
            }
            picks.Add(new LookupPick(option.Value, option.Label, option.RecordId, fields, fill, withheld));
        }
        return picks;
    }

    /// <summary>A source value as the target field stores it: the same type as is, a number as a number, otherwise its
    /// text (labels, names, Jalali dates) in a text field; null when the target cannot hold it.</summary>
    public static JsonNode? FillValue(FieldDef source, FieldDef target, JsonNode? v)
    {
        if (v is null || FormValidator.Empty(v) || !FieldTypes.FillsInto(source, target)) return null;
        if (source.Type == target.Type) return v.DeepClone();
        if (FieldTypes.Numeric.Contains(source.Type) && FieldTypes.Numeric.Contains(target.Type)) return ValueNormalizer.Normalize(target, v);
        var text = ValueText.Display(source, v);
        return text.Length == 0 ? null : JsonValue.Create(text);
    }

    /// <summary>What <see cref="ReadPicks"/> reads for <paramref name="data"/> — the data as the record will hold it, so that
    /// the value of the field a lookup depends on is the one stored (restored when the person may not change it, filled or
    /// calculated when it is derived), as <see cref="ResolveReferences"/> resolves the lookup with it: per lookup that fills
    /// fields or whose columns expressions read, the values it newly points to (not those <paramref name="stored"/> holds)
    /// and that dependsOn value. <see cref="PickQuery.Key"/> tells whether reading again would read anything else.</summary>
    private static PickQuery PickQueries(ParsedSchema schema, JsonObject data, JsonObject? stored)
    {
        var lookups = new List<(FieldDef Field, List<string> Values, string? Depends)>();
        foreach (var f in schema.Fields.Where(schema.ReadsSource))
        {
            var before = stored is null ? [] : KeyTexts(f, stored[f.Key]).OfType<string>().ToHashSet(StringComparer.Ordinal);
            var wanted = KeyTexts(f, data[f.Key]).OfType<string>().Where(v => v.Length > 0 && !before.Contains(v)).Distinct().ToList();
            if (wanted.Count == 0) continue;
            var depends = f.OptionsSource!.DependsOnField is { Length: > 0 } df ? KeyText(schema.Field(df) ?? new FieldDef { Key = df }, data[df]) : null;
            lookups.Add((f, wanted, depends));
        }
        return new PickQuery(lookups, string.Join('\u001e', lookups.Select(l => $"{l.Field.Key}\u001f{l.Depends ?? "\u0000"}\u001f{string.Join('\u001f', l.Values)}")));
    }

    private sealed record PickQuery(IReadOnlyList<(FieldDef Field, List<string> Values, string? Depends)> Lookups, string Key);

    /// <summary>The records the lookups of a <see cref="PickQueries"/> newly point to, read as the person reads them.</summary>
    private async Task<Dictionary<(string Field, string Value), LookupPick>> ReadPicks(NpgsqlTransaction tx, UserContext who, ParsedSchema schema,
        PickQuery query, CancellationToken ct)
    {
        var picks = new Dictionary<(string, string), LookupPick>();
        foreach (var (f, wanted, depends) in query.Lookups)
            foreach (var p in await ReadSource(tx, who, f, schema, wanted, depends, ct)) picks[(f.Key, p.Value)] = p;
        return picks;
    }

    /// <summary>
    /// The data with what lookups take from their records: the record a lookup newly points to gives its value (with the
    /// columns expressions read) and fills its fields (<see cref="LookupPick"/>); a lookup that still points to the record it
    /// held keeps its stored value and fields; an emptied one empties them. Pure, so the save applies it on every pass that
    /// decides the modes, as it applies calculations.
    /// </summary>
    internal static JsonObject ApplyPicks(ParsedSchema schema, JsonObject data, JsonObject? stored, IReadOnlyDictionary<(string Field, string Value), LookupPick> picks)
    {
        JsonObject? next = null;
        JsonObject Next() => next ??= FormValidator.Clone(data);
        foreach (var f in schema.Fields.Where(schema.ReadsSource))
        {
            var v = data[f.Key];
            if (f.Multiple)
            {
                if (v is not JsonArray items) continue;
                var before = stored?[f.Key] as JsonArray;
                var list = new JsonArray();
                foreach (var x in items)
                {
                    var key = KeyText(f, x);
                    var kept = key is null ? null : before?.OfType<JsonObject>().FirstOrDefault(o => KeyText(f, o) == key);
                    list.Add(kept?.DeepClone() ?? (key is not null && picks.TryGetValue((f.Key, key), out var p) ? p.Ref() : x?.DeepClone()));
                }
                if (!JsonNode.DeepEquals(list, v)) Next()[f.Key] = list;
                continue;
            }
            var chosen = KeyText(f, v);
            var targets = schema.FilledBy(f).ToList();
            if (stored is not null && chosen is { Length: > 0 } && chosen == KeyText(f, stored[f.Key]))
            {
                // the same record: its value and what it filled stay as they were taken
                if (!JsonNode.DeepEquals(v, stored[f.Key])) Restore(Next(), stored, f.Key);
                foreach (var t in targets)
                    if (!JsonNode.DeepEquals(data[t.Key], stored[t.Key])) Restore(Next(), stored, t.Key);
                continue;
            }
            var pick = chosen is { Length: > 0 } && picks.TryGetValue((f.Key, chosen), out var hit) ? hit : null;
            if (pick is not null && !JsonNode.DeepEquals(v, pick.Ref())) Next()[f.Key] = pick.Ref();
            foreach (var t in targets)
            {
                var value = pick?.Fill.GetValueOrDefault(t.Key);
                if (!JsonNode.DeepEquals(data[t.Key], value)) Next()[t.Key] = value?.DeepClone();
            }
        }
        return next ?? data;
    }

    /// <summary>What choosing a record in a lookup gives the form (the record page and task forms, before saving): the same
    /// values the save takes (<see cref="ReadSource"/>), as the person may read that record.</summary>
    public async Task<JsonObject> Pick(UserContext who, FormRow form, string field, string value, string? dependsValue, string? version, CancellationToken ct = default)
    {
        who.Require();
        ParsedSchema schema;
        if (version == "draft")
        {
            if (!(await forms.Perms(who, form, ct)).Has(Perm.ManageLists)) throw ApiException.Forbidden();
            schema = ParsedSchema.Parse(form.DraftSchema);
        }
        else if (int.TryParse(version, out var v) && await forms.Version(form.Id, v, ct) is { } s) schema = s.Parsed;
        else schema = (await forms.Current(form, ct)).Parsed;
        var f = schema.Field(field);
        if (f is not { Type: "lookup", OptionsSource: not null }) throw ApiException.NotFound("این فیلد ارجاع به فرم دیگر نیست.");
        if (string.IsNullOrWhiteSpace(value)) throw ApiException.BadRequest("مقدار انتخاب‌شده خالی است.");
        var picks = await ReadSource(null, who, f, schema, [value], dependsValue, ct);
        if (picks.Count == 0) throw ApiException.NotFound($"مقدار «{f.Label}» در فهرست مرجع پیدا نشد.");
        return picks[0].Json();
    }
}
