using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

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
    // RQL text (Core/Conditions/Rql.cs): AND-ed with the other filters; its ORDER BY replaces the sort. Null = the view's
    // own RQL text (if any); "" = none
    string? Rql = null,
    // board columns (records per group with counts) or a calendar/timeline date window instead of a page
    GroupQuery? Group = null,
    WindowQuery? Window = null,
    // only these records (a selection of the records page: export of the chosen rows), still within all of the above
    Guid[]? Ids = null,
    // only the records whose lookup field points to this record (the related records of a record's page)
    RefersTo? Refers = null);

/// <summary>The records whose lookup <paramref name="Field"/> (of one record or several) points to <paramref name="RecordId"/>.</summary>
public sealed record RefersTo(string Field, Guid RecordId);

/// <summary>Board columns: every group of <paramref name="Field"/> (and of the swimlane field <paramref name="Lane"/>) with
/// its count and its first <paramref name="Limit"/> records after <paramref name="Offset"/> (fewer when the groups are many:
/// <see cref="RecordQuery.BoardCap"/> cards in all); <paramref name="Values"/> and <paramref name="Lanes"/> load only those
/// groups (JSON null = «بدون مقدار»), e.g. the next records of one column.</summary>
public sealed record GroupQuery(string Field, int? Limit = null, int? Offset = null, string? Lane = null, JsonArray? Values = null, JsonArray? Lanes = null);

/// <summary>Calendar and timeline: records whose days [<paramref name="Field"/>, <paramref name="End"/>] meet the window
/// [<paramref name="From"/>, <paramref name="To"/>] (dates of Tehran days, inclusive; items spanning the window count).</summary>
public sealed record WindowQuery(string Field, string? From, string? To, string? End = null);

/// <summary>SQL of a board's columns and lanes, or of a calendar's days (Tehran dates).</summary>
public sealed record LayoutSql(string? GroupField = null, string? GroupKey = null, string? GroupLabel = null,
    string? LaneField = null, string? LaneKey = null, string? LaneLabel = null, string? WindowStart = null, string? WindowEnd = null);

/// <summary>
/// Lists of records: the person's visibility predicate (<see cref="RecordSecurity"/>) AND the view's filter AND the
/// request's filter, full-text search (<c>search @@ core.fa_tsquery</c>) or number, sort, group counts and paging.
/// Sensitive fields are neither filterable, sortable nor groupable (board columns and lanes, calendar days included)
/// without ViewSensitive (no probing by filter), and values come back masked; nor are fields hidden from the person — on
/// the records of older versions too, where such a field reads as empty (<see cref="VersionGuard"/>).
/// </summary>
public sealed class RecordQuery(Db db, FormStore forms, RecordSecurity security, ViewStore views, AccessService access, FormValidator validator,
    IEnumerable<ICaseSteps> caseSteps)
{
    public sealed record Built(string Where, DynamicParameters Args, string OrderBy, string? GroupExpr, FieldDef? GroupField, string? GroupSystem,
        ParsedSchema Schema, bool CanViewSensitive, ViewRow? View, JsonObject? Definition, LayoutSql? Layout = null);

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
        var guard = await security.Guard(who, form, schema, canSensitive, ct);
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
        // RQL narrows the rows the person can already read (the security predicate above stays); ORDER BY replaces the sort.
        // A saved view's text runs unless the request brings its own (the advanced search box, pre-filled with it)
        List<RqlSort>? rqlSort = null;
        var rqlText = q.Rql ?? J.Str(def ?? [], "rql");
        if (!string.IsNullOrWhiteSpace(rqlText))
        {
            var parsed = await Rql.ParseResolved(db, access, who, rqlText, RqlFields(schema, canSensitive, hidden), ctx.NowUtc, ct);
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
        if (q.Ids is { } chosen)
        {
            args.Add("chosenIds", chosen);
            where.Add("r.id = any(@chosenIds)");
        }
        if (q.Refers is { } refers)
        {
            // as a filter on the lookup would: never by a field hidden from the person, or sensitive for them, nor on the
            // records of older versions that hide or mask it from them
            var lf = schema.Field(refers.Field);
            if (lf is not { Type: "lookup" } || hidden.Contains(lf.Key) || (lf.Sensitive && !canSensitive)) where.Add("false");
            else
            {
                args.Add("refersTo", refers.RecordId.ToString());
                var k = RecordSecurity.Lit(lf.Key);
                // forms.lookup_refs (migration 0160) is indexed: it narrows to the records pointing to it from any lookup
                where.Add("forms.lookup_refs(r.data) @> array[@refersTo::text]");
                var held = $"(r.data->{k}->>'recordId' = @refersTo or (jsonb_typeof(r.data->{k}) = 'array' and r.data->{k} @> jsonb_build_array(jsonb_build_object('recordId', @refersTo::text))))";
                where.Add(guard.Shown(lf.Key) is { } shown ? $"({shown} and {held})" : held);
                if (Secret(lf.Key)) bySensitive = true;
            }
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

        // board columns and lanes, calendar and timeline days (docs/spec/WORK.md §A): only by a field the person can read —
        // columns, their counts and a date window over a hidden or (without ViewSensitive) sensitive field would show its values;
        // on the records of older versions that hide or mask it from them the field reads as empty there too («بدون مقدار», no day)
        LayoutSql? layout = null;
        if (q.Group is not null && q.Window is not null) throw ApiException.BadRequest("ستون‌های بورد و بازهٔ زمانی با هم خواسته نمی‌شوند.");
        void Readable(string name, string use)
        {
            if (SystemFields.ByKey.ContainsKey(name)) return;
            var f = schema.Field(name) ?? throw ApiException.BadRequest($"فیلد «{name}» در این فرم نیست.");
            if (hidden.Contains(name) || (f.Sensitive && !canSensitive))
                throw ApiException.Forbidden($"{use} بر اساس «{f.Label}» برای شما مجاز نیست؛ این فیلد را نمی‌بینید.");
            if (Secret(name)) bySensitive = true;
        }
        if (q.Group is { } gq)
        {
            if (string.IsNullOrWhiteSpace(gq.Field) || !ViewLayouts.IsBoardField(schema, gq.Field))
                throw ApiException.BadRequest("ستون‌های بورد با این فیلد ساخته نمی‌شوند.");
            Readable(gq.Field, "ستون‌بندی بورد");
            var (groupKey, groupLabel) = KeySql(schema, gq.Field, guard);
            string? laneKey = null, laneLabel = null;
            if (!string.IsNullOrWhiteSpace(gq.Lane))
            {
                if (gq.Lane == gq.Field || !ViewLayouts.IsLaneField(schema, gq.Lane)) throw ApiException.BadRequest("ردیف‌های بورد با این فیلد ساخته نمی‌شوند.");
                Readable(gq.Lane, "ردیف‌بندی بورد");
                (laneKey, laneLabel) = KeySql(schema, gq.Lane, guard);
            }
            if (gq.Values is { } values) where.Add(InValues(groupKey, values, args, "gvals"));
            if (laneKey is not null && gq.Lanes is { } lanes) where.Add(InValues(laneKey, lanes, args, "lvals"));
            layout = new LayoutSql(gq.Field, groupKey, groupLabel, laneKey is null ? null : gq.Lane, laneKey, laneLabel);
        }
        if (q.Window is { } wq)
        {
            if (string.IsNullOrWhiteSpace(wq.Field) || !ViewLayouts.IsDateField(schema, wq.Field)) throw ApiException.BadRequest("بازهٔ زمانی فقط روی فیلد تاریخ است.");
            Readable(wq.Field, "نمایش در تقویم");
            var start = DaySql(schema, wq.Field, guard)!;
            string? end = null;
            if (!string.IsNullOrWhiteSpace(wq.End) && wq.End != wq.Field)
            {
                if (!ViewLayouts.IsDateField(schema, wq.End)) throw ApiException.BadRequest("پایان بازه فقط فیلد تاریخ است.");
                Readable(wq.End, "نمایش در تقویم");
                end = DaySql(schema, wq.End, guard);
            }
            var from = ParseDay(wq.From) ?? throw ApiException.BadRequest("آغاز بازهٔ زمانی درست نیست.");
            var to = ParseDay(wq.To) ?? throw ApiException.BadRequest("پایان بازهٔ زمانی درست نیست.");
            if (to < from || to.DayNumber - from.DayNumber > 1100) throw ApiException.BadRequest("بازهٔ زمانی درست نیست.");
            args.Add("wfrom", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            args.Add("wto", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
            // an item meets the window when it starts before the window ends and ends (or, without an end, starts) after it
            // starts — so items spanning the whole window are in it too; an end before the start reads as the start
            var last = end is null ? start : $"greatest(coalesce({end}, {start}), {start})";
            where.Add($"(({start}) <= cast(@wto as date) and ({last}) >= cast(@wfrom as date))");
            order.Insert(0, $"{start} asc nulls last");
            layout = new LayoutSql(WindowStart: start, WindowEnd: end);
        }

        // ViewSensitive on the form does not reach records with unique permissions that withhold it: when sensitive values
        // decide the result, only records whose sensitive values the person may read take part
        if (bySensitive)
        {
            args.Add("sensitiveAcls", (await access.AclIdsWith(who, Perm.ViewSensitive, ct)).ToArray());
            where.Add("((r.securable_id is null or rs.inherits) or rs.acl_id = any(@sensitiveAcls))");
        }
        return new Built(string.Join(" and ", where), args, string.Join(", ", order), groupExpr, groupField, groupSystem, schema, canSensitive, view, def, layout);
    }

    /// <summary>A board column's or lane's value (text; null = «بدون مقدار») and, for people and units, its label — both
    /// empty on the records of the versions that do not show the field to the person (<paramref name="guard"/>).</summary>
    private static (string Key, string? Label) KeySql(ParsedSchema schema, string field, VersionGuard guard)
    {
        switch (field)
        {
            case "$status": return ("r.status", null);
            case "$owner": return ("r.owner_id::text", "ou.display_name");
            case "$createdBy": return ("r.created_by::text", "cu.display_name");
            case "$orgUnit": return ("r.org_unit_id::text", "(select x.name from iam.org_units x where x.id = r.org_unit_id)");
        }
        var f = schema.Field(field)!;
        var k = RecordSecurity.Lit(f.Key);
        var (key, label) = f.Type switch
        {
            "user" or "group" or "orgUnit" => ($"nullif(r.data->{k}->>'id', '')", $"(r.data->{k}->>'name')"),
            "lookup" => ($"nullif(case when jsonb_typeof(r.data->{k}) = 'object' then r.data->{k}->>'value' else r.data->>{k} end, '')",
                $"(case when jsonb_typeof(r.data->{k}) = 'object' then r.data->{k}->>'label' end)"),
            _ => ($"nullif(r.data->>{k}, '')", (string?)null),
        };
        return (guard.Wrap(f.Key, key), label is null ? null : guard.Wrap(f.Key, label));
    }

    /// <summary>The value is one of the given ones (JSON null in the list = no value).</summary>
    private static string InValues(string expr, JsonArray values, DynamicParameters args, string name)
    {
        var list = values.Take(200).ToList();
        args.Add(name, list.Select(J.Text).OfType<string>().ToArray());
        var parts = new List<string> { $"({expr}) = any(@{name})" };
        if (list.Any(v => v is null)) parts.Add($"({expr}) is null");
        return "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>The Tehran day of a date field (a date-only value is its own day), datetime field or system timestamp — none
    /// on the records of the versions that do not show the field to the person (<paramref name="guard"/>). Tehran time is
    /// core.tehran_time, the clock the calendar (web views/dates.ts), formatJalali and core.jalali_date read.</summary>
    private static string? DaySql(ParsedSchema schema, string field, VersionGuard guard)
    {
        switch (field)
        {
            case "$createdAt": return "core.tehran_time(r.created_at)::date";
            case "$updatedAt": return "core.tehran_time(r.updated_at)::date";
            case "$resolvedAt": return "core.tehran_time(r.resolved_at)::date";
        }
        var f = schema.Field(field);
        if (f is null) return null;
        var k = RecordSecurity.Lit(f.Key);
        var day = f.Type switch
        {
            "date" => $"(core.try_timestamptz(left(r.data->>{k}, 10) || 'T00:00:00Z') at time zone 'UTC')::date",
            "datetime" => $"core.tehran_time(core.try_timestamptz(r.data->>{k}))::date",
            _ => null,
        };
        return day is null ? null : guard.Wrap(f.Key, day);
    }

    /// <summary>A day of a window: 2025-12-01 or Jalali 1404/09/10 (Persian digits too).</summary>
    private static DateOnly? ParseDay(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = PersianText.ToLatinDigits(s).Trim();
        if (t.Length >= 8 && int.TryParse(t[..4], out var y) && y is >= 1200 and <= 1600)
            return Jalali.TryParse(t, out var j) ? DateOnly.FromDateTime(Jalali.ToTehran(j)) : null;
        return DateOnly.TryParseExact(t.Length > 10 ? t[..10] : t, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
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
        // a lookup of several records is a list of values, as a multi-select is (= asks whether it holds one)
        var list = schema.Fields.Where(f => !FieldTypes.NonValue.Contains(f.Type)).Select(f => new RqlField(f.Key, f.Label, f.Type == "lookup" && f.Multiple ? "multiselect" : f.Type,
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
            var kind = FieldTypes.Kind(f);
            var name = prefix + i++;
            if (kind == FieldKind.Number && ConditionEvaluator.Number(v) is { } n)
            {
                args.Add(name, n.ToSql());
                yield return $"{IndexJob.IndexExpr(f, "r.data")} = @{name}::numeric";
            }
            // a date literal matches a stored date by its day (ConditionSql), not as the same text
            else if (kind == FieldKind.Text && f.Type is not ("file" or "image" or "signature") && ConditionEvaluator.DateLiteral(v) is null)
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
        if (f is null || (f.Sensitive && !canSensitive) || f.IsList) return null;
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
            case "$resolvedAt": return ("core.jalali_month(r.resolved_at)", null, field);
        }
        var f = schema.Field(field);
        if (f is null || (f.Sensitive && !canSensitive) || f.Multiple || f.Type is "grid" or "files" or "users" or "file" or "image" or "signature") return (null, null, null);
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

    /// <summary>A page of records with total and (when grouping) group counts over the whole filtered set; board columns
    /// (<see cref="ListQuery.Group"/>) or a calendar's records (<see cref="ListQuery.Window"/>) instead when asked.</summary>
    public async Task<JsonObject> List(UserContext who, FormRow form, ListQuery q, CancellationToken ct = default)
    {
        if (q.Group is not null) return await Grouped(who, form, q, ct);
        if (q.Window is not null) return await Windowed(who, form, q, ct);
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

    private sealed class GroupCount
    {
        public string? Value { get; set; }
        public string? Label { get; set; }
        public string? Lane { get; set; }
        public string? LaneLabel { get; set; }
        public long Count { get; set; }
    }

    /// <summary>The most cards one board request returns, as a calendar or timeline request (a table page holds 500 rows):
    /// with many columns and lanes each cell gets fewer cards than asked, the first cells first, and the others load theirs
    /// with requests of their own (values / lanes).</summary>
    public const int BoardCap = 1000;

    /// <summary>
    /// Board columns: the count of every group (field × swimlane) among the records the person may read, and the first
    /// records of each (after the offset), presented as in the table — at most <see cref="BoardCap"/> in all, so a cell may
    /// get fewer than the limit (the answer's <c>limit</c>) or none. Groups beyond 2000 are not listed.
    /// </summary>
    private async Task<JsonObject> Grouped(UserContext who, FormRow form, ListQuery q, CancellationToken ct)
    {
        var b = await Build(who, form, q with { GroupBy = "" }, ct);
        var L = b.Layout!;
        var limit = Math.Clamp(q.Group!.Limit ?? 20, 1, 100);
        var offset = Math.Clamp(q.Group.Offset ?? 0, 0, 100_000);
        var lane = L.LaneKey ?? "null::text";
        var groups = (await db.Query<GroupCount>($"""
            select {L.GroupKey} as value, max({L.GroupLabel ?? "null::text"}) as label, {lane} as lane, max({L.LaneLabel ?? "null::text"}) as lane_label,
                   count(*) as count
            from forms.records r {RecordStore.NamedJoins} where {b.Where}
            group by 1, 3 order by 3 nulls last, 1 nulls last limit 2000
            """, b.Args, ct)).ToList();
        // the cells that get cards: those with records after the offset, in the board's order, each with as many as the cap
        // leaves (at least one); only their records are read and presented
        var cells = groups.Where(g => g.Count > offset).ToList();
        var perCell = Math.Min(limit, Math.Max(1, BoardCap / Math.Max(1, cells.Count)));
        cells = cells.Take(BoardCap / perCell).ToList();
        var page = new List<(Guid Id, string? Value, string? Lane)>();
        if (cells.Count > 0)
        {
            b.Args.Add("glimit", perCell);
            b.Args.Add("goffset", offset);
            b.Args.Add("gcap", BoardCap);
            b.Args.Add("gcells", new Jsonb(new JsonArray(cells.Select(c => (JsonNode?)new JsonArray(JsonValue.Create(c.Value), JsonValue.Create(c.Lane))).ToArray())));
            page = (await db.Query<(Guid Id, string? Value, string? Lane)>($"""
                select x.id, x.value, x.lane from (
                  select r.id, {L.GroupKey} as value, {lane} as lane,
                         row_number() over (partition by {L.GroupKey}, {lane} order by {b.OrderBy}) as rn
                  from forms.records r {RecordStore.NamedJoins}
                  where {b.Where} and jsonb_build_array({L.GroupKey}, {lane}) in (select jsonb_array_elements(@gcells))
                ) x where x.rn > @goffset and x.rn <= @goffset + @glimit
                order by x.lane nulls last, x.value nulls last, x.rn
                limit @gcap
                """, b.Args, ct)).ToList();
        }
        // the form's workflow for this person: each card's transitions (Items) and the moves of whole columns
        var flow = b.Schema.Workflow is null ? null : await RecordWorkflow.Evaluator.For(db, access, who, b.Schema, ct);
        var items = (await Items(who, form, b, page.Select(p => p.Id).ToList(), ct, flow)).ToDictionary(i => i.Id, i => i.Item);
        var total = groups.Sum(g => g.Count);
        JsonObject? workflow = null;
        if (flow is { Workflow: var wf })
        {
            var closed = form.WorkspaceArchivedAt is not null
                || !who.IsSystem && !(await access.Effective(who, form.SecurableId, ct)).Has(Perm.EditItems)
                || (await security.FieldAccess(who, b.Schema, ct)).GetValueOrDefault(wf.Field) is "hidden" or "readonly";
            workflow = new JsonObject
            {
                ["field"] = wf.Field,
                ["initial"] = wf.Initial,
                ["statuses"] = wf.StatusesJson(),
                ["moves"] = flow.Targets(closed),
            };
        }
        var field = b.Schema.Field(L.GroupField!);
        var laneField = L.LaneField is { } lf ? b.Schema.Field(lf) : null;
        return new JsonObject
        {
            ["groups"] = new JsonArray(groups.Select(g => (JsonNode?)new JsonObject
            {
                ["value"] = g.Value,
                ["label"] = KeyLabel(L.GroupField!, field, g.Value, g.Label),
                ["lane"] = g.Lane,
                ["laneLabel"] = L.LaneField is null ? null : KeyLabel(L.LaneField, laneField, g.Lane, g.LaneLabel),
                ["count"] = g.Count,
                ["records"] = new JsonArray(page.Where(p => p.Value == g.Value && p.Lane == g.Lane)
                    .Select(p => items.TryGetValue(p.Id, out var i) ? (JsonNode?)i : null).Where(i => i is not null).ToArray()),
            }).ToArray()),
            ["total"] = total,
            ["field"] = L.GroupField,
            ["lane"] = L.LaneField,
            // the cards a cell got at most (the request's limit, or fewer under the cap), and the cap of the whole answer
            ["limit"] = perCell,
            ["cap"] = BoardCap,
            ["offset"] = offset,
            // the form's workflow: its statuses in order, with their categories and colours (the board's columns), the initial
            // status (records without one read as it) and the statuses each column's cards may move to (moves)
            ["workflow"] = workflow,
            ["view"] = b.View is null ? null : JsonSerializer.SerializeToNode(ViewStore.Json(b.View), Json.Options),
        };
    }

    /// <summary>Calendar and timeline: the records (presented as in the table) whose days meet the window, earliest first.</summary>
    private async Task<JsonObject> Windowed(UserContext who, FormRow form, ListQuery q, CancellationToken ct)
    {
        var b = await Build(who, form, q with { GroupBy = "" }, ct);
        var size = Math.Clamp(q.PageSize ?? 500, 1, 1000);
        b.Args.Add("limit", size);
        var ids = (await db.Query<Guid>($"""
            select r.id from forms.records r {RecordStore.NamedJoins} where {b.Where} order by {b.OrderBy} limit @limit
            """, b.Args, ct)).ToList();
        var total = await db.Scalar<long>($"select count(*) from forms.records r {RecordSecurity.Join} where {b.Where}", b.Args, ct);
        var items = await Items(who, form, b, ids, ct);
        return new JsonObject
        {
            ["items"] = new JsonArray(items.Select(i => (JsonNode?)i.Item).ToArray()),
            ["total"] = total,
            ["pageSize"] = size,
            ["view"] = b.View is null ? null : JsonSerializer.SerializeToNode(ViewStore.Json(b.View), Json.Options),
        };
    }

    /// <summary>Records by id in the given order, presented for the person, each with whether they may edit it (move it on a
    /// board, drag it in a calendar) — the records page's own rule; the server decides again when the move arrives.</summary>
    private async Task<List<(Guid Id, JsonObject Item)>> Items(UserContext who, FormRow form, Built b, IReadOnlyList<Guid> ids, CancellationToken ct,
        RecordWorkflow.Evaluator? flow = null)
    {
        if (ids.Count == 0) return [];
        var rows = (await db.Query<RecordRow>($"select {RecordStore.NamedCols} from forms.records r {RecordStore.NamedJoins} where r.id = any(@ids)",
            new { ids = ids.ToArray() }, ct)).ToDictionary(r => r.Id);
        var ordered = ids.Where(rows.ContainsKey).Select(id => rows[id]).ToList();
        var args = new DynamicParameters();
        args.Add("ids", ids.ToArray());
        var editPredicate = await security.Predicate(who, form, b.Schema, Perm.EditItems, args, ct);
        var editable = (await db.Query<Guid>($"select r.id from forms.records r {RecordSecurity.Join} where r.id = any(@ids) and {editPredicate}", args, ct)).ToHashSet();
        // a record of a process case changes from the kartable, unless the person designs the list
        var manage = who.IsSystem || (await access.Effective(who, form.SecurableId, ct)).Has(Perm.ManageLists);
        var items = await Present(who, form, b, ordered, ct);
        // nothing moves in a list of an archived workspace (FormStore.RequireWritable)
        var frozen = form.WorkspaceArchivedAt is not null;
        // the transitions of the form's workflow the person may take on each card now: the board offers only those moves
        flow ??= b.Schema.Workflow is null ? null : await RecordWorkflow.Evaluator.For(db, access, who, b.Schema, ct);
        // who set the people fields that name the person on the cards they may move (one statement for the page)
        if (flow is not null && !frozen) await flow.Prepare(ordered.Where(r => editable.Contains(r.Id)), ct);
        // … nor by a person an open step of its case is about (RecordSecurity.AboutThem)
        var about = manage && !frozen
            ? await security.CasesAboutThem(who, ordered.Where(r => r.ProcessInstanceId is not null && editable.Contains(r.Id)).Select(r => r.ProcessInstanceId!.Value).ToList(), ct)
            : new HashSet<Guid>();
        bool CanEdit(RecordRow row) => !frozen && editable.Contains(row.Id) && (row.ProcessInstanceId is not { } instance || manage && !about.Contains(instance));
        // the open steps of the cases of the cards a designer may move: a move keeps to them (RecordPatch), so do the offers
        var cases = flow is null ? [] : ordered.Where(r => r.ProcessInstanceId is not null && CanEdit(r)).Select(r => (r.ProcessInstanceId!.Value, form.Id)).ToList();
        var steps = cases.Count > 0 && caseSteps.FirstOrDefault() is { } stepsOf
            ? await stepsOf.OpenFieldStates(cases, ct)
            : new Dictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>();
        var versions = new Dictionary<int, (ParsedSchema Schema, Dictionary<string, string> Access)>();
        for (var i = 0; i < ordered.Count; i++)
        {
            var row = ordered[i];
            var canEdit = CanEdit(row);
            items[i]["editable"] = canEdit;
            if (flow is null) continue;
            var moves = new JsonArray();
            if (canEdit)
            {
                if (!versions.TryGetValue(row.FormVersion, out var v))
                {
                    var parsed = (await forms.Version(form.Id, row.FormVersion, ct))?.Parsed ?? b.Schema;
                    versions[row.FormVersion] = v = (parsed, await security.FieldAccess(who, parsed, b.Schema, ct));
                }
                var step = row.ProcessInstanceId is { } instance ? steps.GetValueOrDefault((instance, form.Id)) : null;
                moves = flow.Offered(row, v.Schema, v.Access, step, validator);
            }
            items[i]["transitions"] = moves;
        }
        return ordered.Select((r, i) => (r.Id, items[i])).ToList();
    }

    /// <summary>The label of a board column or lane: option labels, the names people and units had when saved, Yes/No.</summary>
    private static string KeyLabel(string key, FieldDef? f, string? value, string? sqlLabel)
    {
        if (value is null) return "بدون مقدار";
        if (key == "$status") return SystemFields.StatusLabels.GetValueOrDefault(value, value);
        if (f?.Type is "select" or "radio") return f.OptionLabel(value) ?? value;
        if (f?.Type is "checkbox" or "switch") return value == "true" ? "بله" : value == "false" ? "خیر" : value;
        return string.IsNullOrWhiteSpace(sqlLabel) ? value : sqlLabel;
    }

    private static string GroupLabel(Built b, string? key)
    {
        if (key is null) return "(خالی)";
        if (b.GroupSystem == "$status") return SystemFields.StatusLabels.GetValueOrDefault(key, key);
        // labels are Persian text: Persian digits in years and dates
        if (b.GroupSystem is "$createdAt" or "$updatedAt" or "$resolvedAt" && key.Length == 7 && int.TryParse(key[5..], out var m) && m is >= 1 and <= 12)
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
        var guard = await security.Guard(who, form, schema, canSensitive: false, ct);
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
        var order = scope == "mine" ? "max(r.updated_at) desc, 1" : "count(*) desc, max(r.updated_at) desc, 1";
        var rows = await db.Query<(string Value, long Count)>($"""
            select r.data->>{k} as value, count(*) as count from forms.records r {RecordSecurity.Join}
            where {string.Join(" and ", where)} group by 1 order by {order} limit @limit
            """, args, ct);
        return rows.Select(r => new JsonObject { ["value"] = r.Value, ["label"] = f.OptionLabel(r.Value) ?? r.Value, ["count"] = r.Count }).ToList();
    }
}
