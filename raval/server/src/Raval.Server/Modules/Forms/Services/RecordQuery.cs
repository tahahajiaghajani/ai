using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

public sealed record ListQuery(
    JsonNode? Filter = null,
    string? Q = null,
    string? Sort = null,
    int Page = 1,
    int? PageSize = null,
    Guid? ViewId = null,
    string? Status = null,
    string? GroupBy = null,
    bool Deleted = false,
    bool Mine = false,
    // RQL text (Core/Conditions/Rql.cs): AND-ed with the other filters; its ORDER BY replaces the sort
    string? Rql = null);

/// <summary>
/// Lists of records: the person's visibility predicate (<see cref="RecordSecurity"/>) AND the view's filter AND the
/// request's filter, full-text search (<c>search @@ core.fa_tsquery</c>) or number, sort, group counts and paging.
/// Sensitive fields are neither filterable, sortable nor groupable without ViewSensitive (no probing by filter), and
/// values come back masked; nor are fields hidden from the person — on the records of older versions too, where such a
/// field reads as empty (<see cref="VersionGuard"/>).
/// </summary>
public sealed class RecordQuery(Db db, FormStore forms, RecordSecurity security, ViewStore views, AccessService access)
{
    public sealed record Built(string Where, DynamicParameters Args, string OrderBy, string? GroupExpr, FieldDef? GroupField, string? GroupSystem,
        ParsedSchema Schema, bool CanViewSensitive, ViewRow? View, JsonObject? Definition);

    public async Task<Built> Build(UserContext who, FormRow form, ListQuery q, CancellationToken ct = default)
    {
        var perms = await access.Effective(who, form.SecurableId, ct);
        if (!perms.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        var schema = (await forms.Current(form, ct)).Parsed;
        var canSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        ViewRow? view = null;
        if (q.ViewId is { } vid) view = await views.Get(who, form.Id, vid, ct) ?? throw ApiException.NotFound("نما پیدا نشد.");
        var def = view?.Definition;

        var args = new DynamicParameters();
        args.Add("formId", form.Id);
        var where = new List<string> { "r.form_id = @formId", q.Deleted ? "r.deleted_at is not null" : "r.deleted_at is null" };
        where.Add(await security.Predicate(who, form, schema, q.Deleted ? Perm.DeleteItems : Perm.ViewItems, args, ct));

        var principals = who.User is { } u ? await access.Principals(u.Id, ct) : null;
        var ctx = principals?.Context(who.Ip) ?? new ConditionContext { UserId = who.User?.Id ?? Guid.Empty };
        // fields hidden for this person (field access) can no more be probed by filter, sort or group than sensitive ones
        var hidden = (await security.FieldAccess(who, schema, ct)).Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        // nor can those the list hides or masks only on the records of older versions: there they read as empty
        var guard = await Guard(who, form, schema, canSensitive, ct);
        // whether sensitive values decide which rows match, their order or their groups (see below)
        var bySensitive = false;
        bool Secret(string name) => canSensitive && !who.IsSystem && guard.Sensitive(name);
        var compiler = new ConditionSql(f =>
        {
            if (hidden.Contains(f)) return null;
            if (RecordSecurity.Resolve(schema, f, canSensitive, guard.SecretCells(f)) is not { } resolved) return null;
            if (Secret(f)) bySensitive = true;
            return (guard.Wrap(f, resolved.Sql), resolved.Kind);
        }, ctx, args, "qf");
        var hintSet = 0;
        foreach (var filter in new[] { def?["filter"], q.Filter })
        {
            if (filter is null || Condition.IsEmpty(filter)) continue;
            var errs = Condition.Validate(filter);
            if (errs.Count > 0) throw ApiException.BadRequest("فیلتر درست نیست: " + string.Join(" ", errs));
            var normalized = RecordSecurity.NormalizeCondition(filter, schema);
            where.Add(compiler.Compile(normalized));
            if (hidden.Count == 0) where.AddRange(IndexHints(normalized, schema, canSensitive, guard, args, $"ih{hintSet++}_"));
        }
        // RQL narrows the rows the person can already read (the security predicate above stays); ORDER BY replaces the sort
        List<RqlSort>? rqlSort = null;
        if (!string.IsNullOrWhiteSpace(q.Rql))
        {
            var parsed = await Rql.ParseResolved(db, access, who, q.Rql, RqlFields(schema, canSensitive, hidden), ctx.NowUtc, ct);
            if (!parsed.Ok) throw Rql.Problem(parsed);
            if (parsed.Condition is { } rql)
            {
                where.Add(compiler.Compile(rql));
                if (hidden.Count == 0) where.AddRange(IndexHints(rql, schema, canSensitive, guard, args, "ihr_"));
            }
            if (parsed.Sort.Count > 0) rqlSort = parsed.Sort;
        }
        if (q.Status is { Length: > 0 } st)
        {
            args.Add("status", st);
            where.Add("r.status = @status");
        }
        if (q.Mine && who.User is { } me)
        {
            args.Add("mine", me.Id);
            where.Add("r.owner_id = @mine");
        }
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var text = q.Q.Trim();
            args.Add("q", text);
            args.Add("qlike", "%" + PersianText.Normalize(text) + "%");
            where.Add("(r.search @@ core.fa_tsquery(@q) or core.fa_normalize(coalesce(r.number, '')) like @qlike or core.fa_normalize(coalesce(r.title, '')) like @qlike)");
        }

        // sort: request "field:dir,…" or the view's [{field, dir}]
        var sorts = new List<(string Field, bool Desc)>();
        if (!string.IsNullOrWhiteSpace(q.Sort))
            foreach (var part in q.Sort.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var bits = part.Split(':');
                sorts.Add((bits[0], bits.Length < 2 || bits[1] != "asc"));
            }
        else if (def?["sort"] is JsonArray vs)
            foreach (var s in vs.OfType<JsonObject>())
                if (J.Str(s, "field") is { } sf) sorts.Add((sf, J.Str(s, "dir") != "asc"));
        if (rqlSort is not null)
        {
            sorts.Clear();
            sorts.AddRange(rqlSort.Select(s => (s.Field, s.Dir == "desc")));
        }

        var groupBy = q.GroupBy ?? J.Str(def ?? [], "groupBy");
        string? groupExpr = null;
        FieldDef? groupField = null;
        string? groupSystem = null;
        if (!string.IsNullOrWhiteSpace(groupBy) && !hidden.Contains(groupBy))
            (groupExpr, groupField, groupSystem) = GroupSql(schema, groupBy, canSensitive, guard);
        if (groupField is not null && Secret(groupField.Key)) bySensitive = true;
        var order = new List<string>();
        if (groupExpr is not null) order.Add($"{groupExpr} nulls last");
        foreach (var (field, desc) in sorts)
            if (!hidden.Contains(field) && SortExpr(schema, field, canSensitive, guard) is { } expr)
            {
                order.Add($"{expr} {(desc ? "desc" : "asc")} nulls last");
                if (Secret(field)) bySensitive = true;
            }
        order.Add("r.created_at desc");
        order.Add("r.id desc");
        // ViewSensitive on the form does not reach records with unique permissions that withhold it: when sensitive values
        // decide the result, only records whose sensitive values the person may read take part
        if (bySensitive)
        {
            args.Add("sensitiveAcls", (await access.AclIdsWith(who, Perm.ViewSensitive, ct)).ToArray());
            where.Add("((r.securable_id is null or rs.inherits) or rs.acl_id = any(@sensitiveAcls))");
        }
        return new Built(string.Join(" and ", where), args, string.Join(", ", order), groupExpr, groupField, groupSystem, schema, canSensitive, view, def);
    }

    /// <summary>The fields RQL may name in this form for this person: the current schema and the record's system columns;
    /// sensitive fields (without ViewSensitive) and fields hidden from the person are known but not filterable. A field the
    /// person may not read only on the records of older versions stays filterable: it reads as empty there (<see cref="VersionGuard"/>).</summary>
    public async Task<List<RqlField>> RqlFields(UserContext who, FormRow form, CancellationToken ct = default)
    {
        var perms = await access.Effective(who, form.SecurableId, ct);
        var schema = (await forms.Current(form, ct)).Parsed;
        var hidden = (await security.FieldAccess(who, schema, ct)).Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        return RqlFields(schema, who.IsSystem || perms.Has(Perm.ViewSensitive), hidden);
    }

    public static List<RqlField> RqlFields(ParsedSchema schema, bool canSensitive, IReadOnlySet<string> hidden)
    {
        var list = schema.Fields.Where(f => !FieldTypes.NonValue.Contains(f.Type)).Select(f => new RqlField(f.Key, f.Label, f.Type,
            f.HasStaticOptions ? f.Options!.Select(o => new RqlOption(o.Value, o.Label)).ToList() : null,
            (!f.Sensitive || canSensitive) && !hidden.Contains(f.Key), f.Sensitive)).ToList();
        list.AddRange(SystemFields.All.Select(s => new RqlField(s.Key, s.Label, s.Type,
            s.Key == "$status" ? SystemFields.StatusLabels.Select(x => new RqlOption(x.Key, x.Value)).ToList() : null)));
        return list;
    }

    /// <summary>Extra predicates an expression index can serve (implied by the condition, so results do not change).
    /// Each condition gets its own parameter prefix. None for a field the person may not read on every record.</summary>
    private static IEnumerable<string> IndexHints(JsonNode? cond, ParsedSchema schema, bool canSensitive, VersionGuard guard, DynamicParameters args, string prefix)
    {
        IEnumerable<JsonObject> Leaves(JsonNode? c) =>
            c is JsonObject o && o["all"] is JsonArray all ? all.SelectMany(Leaves) : c is JsonObject leaf && leaf.ContainsKey("field") ? [leaf] : [];
        var i = 0;
        foreach (var leaf in Leaves(cond))
        {
            if (J.Str(leaf, "op") != "eq" || leaf.ContainsKey("ref") || leaf["value"] is not JsonValue v || J.Text(v) is not { Length: > 0 } text) continue;
            if (schema.Field(J.Str(leaf, "field") ?? "") is not { Indexed: true } f || (f.Sensitive && !canSensitive) || guard.Closed(f.Key)) continue;
            var kind = FieldTypes.Kind(f.Type);
            var name = prefix + i++;
            if (kind == FieldKind.Number && ConditionEvaluator.Num(v) is { } n)
            {
                args.Add(name, n);
                yield return $"{IndexJob.IndexExpr(f, "r.data")} = @{name}::numeric";
            }
            else if (kind == FieldKind.Text && f.Type is not ("file" or "image" or "signature"))
            {
                args.Add(name, text);
                yield return $"{IndexJob.IndexExpr(f, "r.data")} = core.fa_normalize(@{name})";
            }
        }
    }

    private static string? SortExpr(ParsedSchema schema, string field, bool canSensitive, VersionGuard guard)
    {
        if (SystemFields.ByKey.TryGetValue(field, out var s))
            return field switch
            {
                "$createdBy" => "cu.display_name",
                "$updatedBy" => "uu.display_name",
                "$owner" => "ou.display_name",
                _ => s.Sql,
            };
        var f = schema.Field(field);
        if (f is null || (f.Sensitive && !canSensitive) || f.Type is "grid" or "files" or "users" or "multiselect" or "checkboxes") return null;
        return guard.Wrap(f.Key, RecordSecurity.SortSql(f));
    }

    private static (string?, FieldDef?, string?) GroupSql(ParsedSchema schema, string field, bool canSensitive, VersionGuard guard)
    {
        switch (field)
        {
            case "$status": return ("r.status", null, field);
            case "$createdBy": return ("cu.display_name", null, field);
            case "$owner": return ("ou.display_name", null, field);
            case "$updatedBy": return ("uu.display_name", null, field);
            case "$orgUnit": return ("(select name from iam.org_units x where x.id = r.org_unit_id)", null, field);
            case "$createdAt": return ("core.jalali_month(r.created_at)", null, field);
            case "$updatedAt": return ("core.jalali_month(r.updated_at)", null, field);
        }
        var f = schema.Field(field);
        if (f is null || (f.Sensitive && !canSensitive) || f.Type is "grid" or "files" or "users" or "file" or "image" or "signature") return (null, null, null);
        var k = RecordSecurity.Lit(f.Key);
        var expr = f.Type switch
        {
            "user" or "group" or "orgUnit" => $"(r.data->{k}->>'name')",
            "lookup" => $"coalesce(r.data->{k}->>'label', r.data->{k}->>'value')",
            "datetime" => $"core.jalali_date(core.try_timestamptz(r.data->>{k}))",
            "date" => $"core.jalali_date(core.try_timestamptz((r.data->>{k}) || 'T12:00:00Z'))",
            _ => $"(r.data->>{k})",
        };
        return (guard.Wrap(f.Key, expr), f, null);
    }

    /// <summary>What of the form's fields this person may not read on the records of older versions (see
    /// <see cref="VersionGuard"/>): fields hidden for them there, or sensitive there when <paramref name="canSensitive"/> is
    /// false. The current version's rules hold for every record and are applied apart.</summary>
    public async Task<VersionGuard> Guard(UserContext who, FormRow form, ParsedSchema current, bool canSensitive, CancellationToken ct = default)
    {
        var closedIn = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var sensitive = new HashSet<string>(StringComparer.Ordinal);
        var cells = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void Note(FieldDef f)
        {
            if (f.Sensitive) sensitive.Add(f.Key);
            if (f.Type != "grid") return;
            foreach (var c in (f.Components ?? []).Where(c => c.Sensitive))
            {
                sensitive.Add(f.Key);
                if (!cells.TryGetValue(f.Key, out var set)) cells[f.Key] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(c.Key);
            }
        }
        foreach (var f in current.Fields) Note(f);
        foreach (var (version, fields) in await Restrictions(form, ct))
        {
            var fieldAccess = await security.FieldAccess(who, fields, ct);
            foreach (var f in fields)
            {
                Note(f);
                if (fieldAccess.GetValueOrDefault(f.Key) != "hidden" && !(f.Sensitive && !canSensitive)) continue;
                if (!closedIn.TryGetValue(f.Key, out var versions)) closedIn[f.Key] = versions = [];
                versions.Add(version);
            }
        }
        return new VersionGuard(closedIn.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal), sensitive,
            cells.ToDictionary(x => x.Key, x => x.Value.ToArray(), StringComparer.Ordinal));
    }

    // what each older version restricts, kept small per version (versions never change; their schemas are not kept for it)
    private readonly ConcurrentDictionary<(Guid Form, int Version), FieldDef[]> _restrictions = new();

    /// <summary>The fields of each version before the current one that restrict reading — hidden from someone, sensitive,
    /// or a grid with sensitive cells — oldest first (versions without any are left out).</summary>
    private async Task<List<(int Version, FieldDef[] Fields)>> Restrictions(FormRow form, CancellationToken ct)
    {
        var result = new List<(int, FieldDef[])>();
        if (form.CurrentVersion is not { } current || current <= 1) return result;
        var missing = Enumerable.Range(1, current - 1).Where(v => !_restrictions.ContainsKey((form.Id, v))).ToArray();
        if (missing.Length > 0)
        {
            var found = (await db.Query<(int Version, JsonObject Schema)>(
                "select version, schema from forms.form_versions where form_id = @formId and version = any(@missing)", new { formId = form.Id, missing }, ct))
                .ToDictionary(x => x.Version, x => x.Schema);
            foreach (var v in missing)
                _restrictions[(form.Id, v)] = found.TryGetValue(v, out var raw)
                    ? ParsedSchema.Parse(raw).Fields.Where(f => f.Sensitive || f.Access?.HiddenFor.Count > 0 || f.Components?.Any(c => c.Sensitive) == true).ToArray()
                    : [];
        }
        for (var v = 1; v < current; v++)
            if (_restrictions.TryGetValue((form.Id, v), out var fields) && fields.Length > 0) result.Add((v, fields));
        return result;
    }

    /// <summary>A page of records with total and (when grouping) group counts over the whole filtered set.</summary>
    public async Task<JsonObject> List(UserContext who, FormRow form, ListQuery q, CancellationToken ct = default)
    {
        var b = await Build(who, form, q, ct);
        var size = Math.Clamp(q.PageSize ?? J.Int(b.Definition ?? [], "pageSize") ?? 50, 1, 500);
        var page = Math.Max(1, q.Page);
        b.Args.Add("limit", size);
        b.Args.Add("offset", (page - 1) * size);
        var rows = (await db.Query<RecordRow>($"""
            select {RecordStore.NamedCols} from forms.records r {RecordStore.NamedJoins}
            where {b.Where} order by {b.OrderBy} limit @limit offset @offset
            """, b.Args, ct)).ToList();
        var total = await db.Scalar<long>($"select count(*) from forms.records r {RecordSecurity.Join} where {b.Where}", b.Args, ct);
        var items = await Present(who, form, b, rows, ct);
        var result = new JsonObject
        {
            ["items"] = new JsonArray(items.Select(i => (JsonNode?)i).ToArray()),
            ["total"] = total,
            ["page"] = page,
            ["pageSize"] = size,
            ["view"] = b.View is null ? null : JsonSerializer.SerializeToNode(ViewStore.Json(b.View), Json.Options),
        };
        if (b.GroupExpr is not null)
        {
            var groups = await db.Query<(string? Key, long Count)>($"""
                select {b.GroupExpr} as key, count(*) as count from forms.records r {RecordStore.NamedJoins}
                where {b.Where} group by 1 order by 1 nulls last limit 500
                """, b.Args, ct);
            result["groups"] = new JsonArray(groups.Select(g => (JsonNode?)new JsonObject
            {
                ["value"] = g.Key,
                ["label"] = GroupLabel(b, g.Key),
                ["count"] = g.Count,
            }).ToArray());
            result["groupBy"] = b.GroupField?.Key ?? b.GroupSystem;
        }
        return result;
    }

    private static string GroupLabel(Built b, string? key)
    {
        if (key is null) return "(خالی)";
        if (b.GroupSystem == "$status") return SystemFields.StatusLabels.GetValueOrDefault(key, key);
        // labels are Persian text: Persian digits in years and dates
        if (b.GroupSystem is "$createdAt" or "$updatedAt" && key.Length == 7 && int.TryParse(key[5..], out var m) && m is >= 1 and <= 12)
            return Jalali.MonthNames[m - 1] + " " + PersianText.ToPersianDigits(key[..4]);
        if (b.GroupField is { } f)
        {
            if (f.Type is "select" or "radio") return f.OptionLabel(key) ?? key;
            if (f.Type is "checkbox" or "switch") return key == "true" ? "بله" : "خیر";
            if (f.Type is "multiselect" or "checkboxes" && JsonNode.Parse(key) is JsonArray a) return string.Join("، ", a.Select(x => f.OptionLabel(J.Text(x)) ?? ""));
            if (f.Type is "date" or "datetime") return PersianText.ToPersianDigits(key.Replace('-', '/'));
        }
        return key;
    }

    /// <summary>Rows as the person may see them (masked, hidden fields removed), schema per record version (its field access
    /// together with the current version's); a record with unique permissions is masked by its own ACL, as on its page.</summary>
    public async Task<List<JsonObject>> Present(UserContext who, FormRow form, Built b, IReadOnlyList<RecordRow> rows, CancellationToken ct)
    {
        var schemas = new Dictionary<int, (ParsedSchema Schema, Dictionary<string, string> Access)>();
        var unique = new Dictionary<Guid, bool>();
        var items = new List<JsonObject>();
        foreach (var r in rows)
        {
            if (!schemas.TryGetValue(r.FormVersion, out var s))
            {
                var parsed = (await forms.Version(form.Id, r.FormVersion, ct))?.Parsed ?? b.Schema;
                s = (parsed, await security.FieldAccess(who, parsed, b.Schema, ct));
                schemas[r.FormVersion] = s;
            }
            var canSensitive = b.CanViewSensitive;
            if (r.UniquePermissions && !who.IsSystem && r.SecurableId is { } sid)
            {
                if (!unique.TryGetValue(sid, out canSensitive))
                    unique[sid] = canSensitive = (await security.RecordPerms(who, form, sid, ct)).Has(Perm.ViewSensitive);
            }
            var masked = new List<string>();
            var data = RecordSecurity.ForReader(r.Data, s.Schema, b.Schema, canSensitive, s.Access, masked);
            var item = RecordStore.RecordJson(r, data);
            item["masked"] = new JsonArray(masked.Select(m => (JsonNode?)m).ToArray());
            items.Add(item);
        }
        return items;
    }

    /// <summary>Most frequent values of a field among the records the person may read (scope "all"), or the person's own
    /// latest values (scope "mine"). No model is involved; sensitive fields give nothing, nor do records of versions in
    /// which the field was sensitive or hidden from the person.</summary>
    public async Task<List<JsonObject>> Suggest(UserContext who, FormRow form, string field, string? prefix, string scope, int limit, CancellationToken ct = default)
    {
        var perms = await access.Effective(who, form.SecurableId, ct);
        if (!perms.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        var schema = (await forms.Current(form, ct)).Parsed;
        var f = schema.Field(field);
        if (f is null || f.Sensitive || !(FieldTypes.TextLike.Contains(f.Type) || FieldTypes.Numeric.Contains(f.Type)) || f.Type is "date" or "datetime" or "time" or "autonumber")
            return [];
        if ((await security.FieldAccess(who, schema, ct)).GetValueOrDefault(f.Key) == "hidden") return [];
        var args = new DynamicParameters();
        args.Add("formId", form.Id);
        args.Add("limit", Math.Clamp(limit, 1, 50));
        var k = RecordSecurity.Lit(f.Key);
        var guard = await Guard(who, form, schema, canSensitive: false, ct);
        var where = new List<string> { "r.form_id = @formId", "r.deleted_at is null", $"coalesce({guard.Wrap(f.Key, $"r.data->>{k}")}, '') <> ''" };
        where.Add(await security.Predicate(who, form, schema, Perm.ViewItems, args, ct));
        if (scope == "mine")
        {
            args.Add("me", who.Id);
            where.Add("r.owner_id = @me");
        }
        if (!string.IsNullOrWhiteSpace(prefix))
        {
            args.Add("prefix", PersianText.Normalize(prefix.Trim()) + "%");
            where.Add($"core.fa_normalize(r.data->>{k}) like @prefix");
        }
        var order = scope == "mine" ? "max(r.updated_at) desc" : "count(*) desc, max(r.updated_at) desc";
        var rows = await db.Query<(string Value, long Count)>($"""
            select r.data->>{k} as value, count(*) as count from forms.records r {RecordSecurity.Join}
            where {string.Join(" and ", where)} group by 1 order by {order} limit @limit
            """, args, ct);
        return rows.Select(r => new JsonObject { ["value"] = r.Value, ["label"] = f.OptionLabel(r.Value) ?? r.Value, ["count"] = r.Count }).ToList();
    }
}

/// <summary>
/// The fields one person may not read on the records of some older versions of a form only: hidden for them, or
/// sensitive without ViewSensitive, in the version a record was saved under — <see cref="RecordQuery.Present"/> leaves
/// such a field out or masks it on those records although a newer version lifted that. Filters, sorts and groups read it
/// there as empty (<see cref="Wrap"/>), so none of them reveals a value the list does not show. The current version's
/// rules hold for every record and are applied apart.
/// </summary>
public sealed class VersionGuard(IReadOnlyDictionary<string, int[]> closedIn, IReadOnlySet<string> sensitive, IReadOnlyDictionary<string, string[]> secretCells)
{
    /// <summary>Whether the records of some version do not show the field to the person.</summary>
    public bool Closed(string field) => closedIn.ContainsKey(field);

    /// <summary>The SQL of a field's value as the person reads it: null on the records of the versions that do not show it.</summary>
    public string Wrap(string field, string sql) =>
        closedIn.TryGetValue(field, out var versions)
            ? $"(case when r.form_version in ({string.Join(", ", versions.Select(v => v.ToString(CultureInfo.InvariantCulture)))}) then null else {sql} end)"
            : sql;

    /// <summary>Whether the field, or a cell of the grid, is sensitive in the current version or in an older one.</summary>
    public bool Sensitive(string field) => sensitive.Contains(field);

    /// <summary>The cells of a grid sensitive in some version: its rows are read without them by people without ViewSensitive.</summary>
    public IReadOnlyCollection<string> SecretCells(string grid) => secretCells.TryGetValue(grid, out var cells) ? cells : [];
}
