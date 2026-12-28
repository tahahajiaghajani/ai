using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

public sealed class ViewRow
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public string Name { get; set; } = "";
    public Guid? OwnerId { get; set; }
    public JsonObject Definition { get; set; } = new();
    public bool IsDefault { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed record ViewInput(string Name, bool Shared, JsonObject? Definition, bool IsDefault);

/// <summary>
/// Saved list views: a layout, columns, a condition filter, the advanced search's RQL text, sort, group by and page
/// size, plus one options object per layout. Personal views (owner = the person) need only to see the form; shared
/// views (owner null) are managed by list designers (ManageLists).
/// Definition: { layout: "table" | "board" | "calendar" | "timeline", columns: string[], filter: Condition|null,
/// rql: string|null, sort: [{field, dir}], groupBy: string|null, pageSize: number, board: {…}|null, calendar: {…}|null,
/// timeline: {…}|null } (docs/spec/WORK.md §A). Views saved before layouts existed read as tables.
/// </summary>
public sealed class ViewStore(Db db, AccessService access, AuditService audit, FormStore forms)
{
    public async Task<List<ViewRow>> List(UserContext who, FormRow form, CancellationToken ct = default)
    {
        await access.Demand(who, form.SecurableId, Perm.BrowseStructure, ct);
        return (await db.Query<ViewRow>("""
            select id, form_id, name, owner_id, definition, is_default, created_at from forms.views
            where form_id = @formId and (owner_id is null or owner_id = @me)
            order by owner_id nulls first, is_default desc, name
            """, new { formId = form.Id, me = who.Id }, ct)).ToList();
    }

    /// <summary>A view the person may use (shared or their own).</summary>
    public async Task<ViewRow?> Get(UserContext who, Guid formId, Guid viewId, CancellationToken ct = default) =>
        await db.One<ViewRow>("""
            select id, form_id, name, owner_id, definition, is_default, created_at from forms.views
            where id = @viewId and form_id = @formId and (owner_id is null or owner_id = @me)
            """, new { viewId, formId, me = who.Id }, ct);

    public async Task<ViewRow?> Default(UserContext who, Guid formId, CancellationToken ct = default) =>
        await db.One<ViewRow>("""
            select id, form_id, name, owner_id, definition, is_default, created_at from forms.views
            where form_id = @formId and is_default and (owner_id is null or owner_id = @me)
            order by owner_id nulls last limit 1
            """, new { formId, me = who.Id }, ct);

    public async Task<Guid> Create(UserContext who, FormRow form, ViewInput input, CancellationToken ct = default)
    {
        await DemandFor(who, form, input.Shared, ct);
        var def = await Validate(form, input, ct);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            if (input.IsDefault)
                await c.ExecuteAsync(tx.Cmd("update forms.views set is_default = false where form_id = @formId and owner_id is not distinct from @owner",
                    new { formId = form.Id, owner = input.Shared ? null : (Guid?)who.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.views (id, form_id, name, owner_id, definition, is_default) values (@id, @formId, @name, @owner, @def, @isDefault)
                """, new { id, formId = form.Id, name = input.Name.Trim(), owner = input.Shared ? null : (Guid?)who.Id, def = new Jsonb(def), isDefault = input.IsDefault }, ct));
            if (input.Shared) await audit.Write(who, "form.view_created", "form", form.Id.ToString(), new { view = id, name = input.Name }, form.WorkspaceId, tx, ct);
        }, ct);
        return id;
    }

    public async Task Update(UserContext who, FormRow form, Guid viewId, ViewInput input, CancellationToken ct = default)
    {
        var view = await Get(who, form.Id, viewId, ct) ?? throw ApiException.NotFound("نما پیدا نشد.");
        await DemandFor(who, form, view.OwnerId is null, ct);
        var def = await Validate(form, input, ct);
        await db.Tx(async (c, tx) =>
        {
            if (input.IsDefault)
                await c.ExecuteAsync(tx.Cmd("update forms.views set is_default = false where form_id = @formId and owner_id is not distinct from @owner and id <> @viewId",
                    new { formId = form.Id, owner = view.OwnerId, viewId }, ct));
            await c.ExecuteAsync(tx.Cmd("update forms.views set name = @name, definition = @def, is_default = @isDefault where id = @viewId",
                new { viewId, name = input.Name.Trim(), def = new Jsonb(def), isDefault = input.IsDefault }, ct));
            if (view.OwnerId is null) await audit.Write(who, "form.view_updated", "form", form.Id.ToString(), new { view = viewId, name = input.Name }, form.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Delete(UserContext who, FormRow form, Guid viewId, CancellationToken ct = default)
    {
        var view = await Get(who, form.Id, viewId, ct) ?? throw ApiException.NotFound("نما پیدا نشد.");
        await DemandFor(who, form, view.OwnerId is null, ct);
        await db.Exec("delete from forms.views where id = @viewId", new { viewId }, ct);
        if (view.OwnerId is null) await audit.Write(who, "form.view_deleted", "form", form.Id.ToString(), new { view = viewId, view.Name }, form.WorkspaceId, ct: ct);
    }

    private async Task DemandFor(UserContext who, FormRow form, bool shared, CancellationToken ct)
    {
        if (shared) await access.Demand(who, form.SecurableId, Perm.ManageLists, ct, "نمای مشترک را فقط طراحان فهرست می‌سازند.");
        else await access.Demand(who, form.SecurableId, Perm.BrowseStructure, ct);
    }

    private async Task<JsonObject> Validate(FormRow form, ViewInput input, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.Name)) errors["name"] = ["نام نما لازم است."];
        var schema = (await forms.Current(form, ct)).Parsed;
        bool Known(string k) => SystemFields.ByKey.ContainsKey(k) || schema.Field(k) is not null;
        var d = input.Definition ?? new JsonObject();
        var def = new JsonObject();
        var layout = J.Str(d, "layout") ?? ViewLayouts.Table;
        if (!ViewLayouts.All.Contains(layout))
        {
            errors["layout"] = ["چیدمان نما شناخته نیست؛ جدول، بورد، تقویم یا زمان‌بندی را انتخاب کنید."];
            layout = ViewLayouts.Table;
        }
        def["layout"] = layout;
        var columns = (d["columns"] as JsonArray ?? []).Select(J.Text).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct().ToList();
        var unknown = columns.Where(c => !Known(c!)).ToList();
        if (unknown.Count > 0) errors["columns"] = [$"ستون‌های ناشناخته: {string.Join("، ", unknown)}"];
        def["columns"] = new JsonArray(columns.Select(c => (JsonNode?)c).ToArray());
        if (d["filter"] is JsonObject filter && !Condition.IsEmpty(filter))
        {
            var ce = Condition.Validate(filter, Known);
            if (ce.Count > 0) errors["filter"] = [.. ce];
            def["filter"] = filter.DeepClone();
        }
        else def["filter"] = null;
        // the advanced search's text: kept as written (relative dates and functions stay relative) and parsed for the
        // reader at every query, where it narrows the rows they may read like the request's own RQL
        var rql = J.Str(d, "rql")?.Trim();
        if (!string.IsNullOrEmpty(rql))
        {
            var parsed = Rql.Parse(rql, RecordQuery.RqlFields(schema, canSensitive: true, new HashSet<string>()));
            if (!parsed.Ok) errors["rql"] = [.. parsed.Errors.Select(e => e.Message).Distinct()];
            def["rql"] = rql;
        }
        else def["rql"] = null;
        var sort = new JsonArray();
        foreach (var s in (d["sort"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var field = J.Str(s, "field");
            if (field is null || !Known(field)) { errors["sort"] = [$"ستون مرتب‌سازی «{field}» شناخته نیست."]; continue; }
            sort.Add(new JsonObject { ["field"] = field, ["dir"] = J.Str(s, "dir") == "asc" ? "asc" : "desc" });
        }
        def["sort"] = sort;
        var groupBy = J.Str(d, "groupBy");
        if (!string.IsNullOrWhiteSpace(groupBy) && !Known(groupBy)) errors["groupBy"] = [$"ستون گروه‌بندی «{groupBy}» شناخته نیست."];
        def["groupBy"] = string.IsNullOrWhiteSpace(groupBy) ? null : groupBy;
        def["pageSize"] = Math.Clamp(J.Int(d, "pageSize") ?? 50, 5, 500);

        // one options object per layout (switching a view's layout keeps the others); the chosen one is required
        var check = new LayoutCheck(schema, errors);
        def["board"] = d["board"] is JsonObject board ? check.Board(board) : null;
        def["calendar"] = d["calendar"] is JsonObject calendar ? check.Calendar(calendar) : null;
        def["timeline"] = d["timeline"] is JsonObject timeline ? check.Timeline(timeline) : null;
        if (layout != ViewLayouts.Table && def[layout] is null && !errors.Keys.Any(k => k.StartsWith(layout + ".", StringComparison.Ordinal)))
            errors[layout] = [$"تنظیمات چیدمان «{ViewLayouts.Label(layout)}» لازم است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return def;
    }

    /// <summary>A definition as readers get it: views saved before layouts existed are tables.</summary>
    public static JsonObject Normalize(JsonObject? definition)
    {
        var def = definition?.DeepClone() as JsonObject ?? new JsonObject();
        if (J.Str(def, "layout") is not { } layout || !ViewLayouts.All.Contains(layout)) def["layout"] = ViewLayouts.Table;
        return def;
    }

    public static object Json(ViewRow v) => new { v.Id, v.Name, shared = v.OwnerId is null, v.OwnerId, Definition = Normalize(v.Definition), v.IsDefault, v.CreatedAt };

    /// <summary>Checks and normalises the options of the board, calendar and timeline layouts against the form's fields.</summary>
    private sealed class LayoutCheck(ParsedSchema schema, Dictionary<string, string[]> errors)
    {
        private string Label(string key) => SystemFields.ByKey.TryGetValue(key, out var s) ? s.Label : schema.Field(key)?.Label ?? key;
        private bool Known(string k) => SystemFields.ByKey.ContainsKey(k) || schema.Field(k) is not null;
        private void Error(string key, string message) => errors.TryAdd(key, [message]);

        /// <summary>An optional field key of the right kind (null when absent or wrong, with an error for the latter).</summary>
        private string? Field(JsonObject o, string prop, string errorKey, Func<string, bool> fits, string wrong)
        {
            var key = J.Str(o, prop);
            if (string.IsNullOrWhiteSpace(key)) return null;
            if (!Known(key)) { Error(errorKey, $"فیلد «{key}» در این فرم نیست."); return null; }
            if (!fits(key)) { Error(errorKey, $"«{Label(key)}» {wrong}"); return null; }
            return key;
        }

        private List<string> FieldList(JsonObject o, string prop, string errorKey, int max)
        {
            var list = (o[prop] as JsonArray ?? []).Select(J.Text).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).Distinct().ToList();
            var unknown = list.Where(k => !Known(k)).ToList();
            if (unknown.Count > 0) Error(errorKey, $"فیلدهای ناشناخته: {string.Join("، ", unknown)}");
            if (list.Count > max) Error(errorKey, $"حداکثر {FormatNumber(max)} فیلد روی کارت نشان داده می‌شود.");
            return list.Where(Known).Take(max).ToList();
        }

        private static string FormatNumber(int n) => Raval.Core.Persian.PersianText.ToPersianDigits(n.ToString());

        private static JsonArray Keys(IEnumerable<string> keys) => new(keys.Select(k => (JsonNode?)k).ToArray());

        public JsonObject Board(JsonObject b)
        {
            const string wrong = "برای ستون‌های بورد مناسب نیست؛ فیلد فهرستی، گزینه‌ای، کاربر، واحد سازمانی، وضعیت یا مالک انتخاب کنید.";
            var field = Field(b, "field", "board.field", k => ViewLayouts.IsBoardField(schema, k), wrong);
            if (field is null && string.IsNullOrWhiteSpace(J.Str(b, "field"))) Error("board.field", "فیلدی که ستون‌های بورد را می‌سازد انتخاب کنید.");
            var columns = new JsonArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in (b["columns"] as JsonArray ?? []).OfType<JsonObject>().Take(101))
            {
                var value = c["value"] is null ? null : J.Text(c["value"]);
                if (!seen.Add(value ?? "\u0000")) { Error("board.columns", "هر ستون یک بار می‌آید."); continue; }
                if (value is not null && field is not null && !ViewLayouts.ColumnValueFits(schema, field, value))
                {
                    Error("board.columns", $"«{value}» مقداری از «{Label(field)}» نیست.");
                    continue;
                }
                var label = J.Str(c, "label")?.Trim();
                if (label is { Length: > 100 }) label = label[..100];
                var wip = J.Num(c, "wip");
                if (wip is { } w && (w < 1 || w > 100_000 || w != Math.Floor(w))) { Error("board.columns", "سقف کار در جریان باید عددی درست و مثبت باشد."); wip = null; }
                columns.Add(new JsonObject { ["value"] = value, ["label"] = string.IsNullOrEmpty(label) ? null : label, ["wip"] = wip is { } n ? (int)n : null });
            }
            if (columns.Count > 100) Error("board.columns", "بورد حداکثر ۱۰۰ ستون دارد.");
            var lane = Field(b, "swimlane", "board.swimlane", k => ViewLayouts.IsLaneField(schema, k), "برای ردیف‌بندی بورد مناسب نیست.");
            if (lane is not null && lane == field) { Error("board.swimlane", "ردیف‌ها و ستون‌های بورد با یک فیلد ساخته نمی‌شوند."); lane = null; }
            return new JsonObject
            {
                ["field"] = field,
                ["columns"] = columns.Count > 0 ? columns : null,
                ["hideEmpty"] = J.Bool(b, "hideEmpty"),
                ["swimlane"] = lane,
                ["cardFields"] = Keys(FieldList(b, "cardFields", "board.cardFields", 8)),
                ["colorField"] = Field(b, "colorField", "board.colorField", k => ViewLayouts.IsColorField(schema, k), "برای رنگ کارت‌ها مناسب نیست؛ فیلد فهرستی یا گزینه‌ای انتخاب کنید."),
            };
        }

        public JsonObject Calendar(JsonObject c)
        {
            const string notDate = "فیلد تاریخ نیست.";
            var start = Field(c, "start", "calendar.start", k => ViewLayouts.IsDateField(schema, k), notDate);
            if (start is null && string.IsNullOrWhiteSpace(J.Str(c, "start"))) Error("calendar.start", "فیلد تاریخی که رکوردها را در تقویم می‌نشاند انتخاب کنید.");
            var end = Field(c, "end", "calendar.end", k => ViewLayouts.IsDateField(schema, k), notDate);
            if (end is not null && end == start) end = null;
            return new JsonObject
            {
                ["start"] = start,
                ["end"] = end,
                ["titleField"] = Field(c, "titleField", "calendar.titleField", _ => true, ""),
                ["colorField"] = Field(c, "colorField", "calendar.colorField", k => ViewLayouts.IsColorField(schema, k), "برای رنگ مناسب نیست؛ فیلد فهرستی یا گزینه‌ای انتخاب کنید."),
            };
        }

        public JsonObject Timeline(JsonObject t)
        {
            const string notDate = "فیلد تاریخ نیست.";
            var start = Field(t, "start", "timeline.start", k => ViewLayouts.IsDateField(schema, k), notDate);
            if (start is null && string.IsNullOrWhiteSpace(J.Str(t, "start"))) Error("timeline.start", "فیلد تاریخ آغاز را انتخاب کنید.");
            var end = Field(t, "end", "timeline.end", k => ViewLayouts.IsDateField(schema, k), notDate);
            if (end is null && string.IsNullOrWhiteSpace(J.Str(t, "end"))) Error("timeline.end", "فیلد تاریخ پایان را انتخاب کنید.");
            if (end is not null && end == start) { Error("timeline.end", "آغاز و پایان دو فیلد جدا هستند."); end = null; }
            return new JsonObject
            {
                ["start"] = start,
                ["end"] = end,
                ["groupBy"] = Field(t, "groupBy", "timeline.groupBy", k => ViewLayouts.IsLaneField(schema, k), "برای گروه‌بندی ردیف‌ها مناسب نیست."),
                ["titleField"] = Field(t, "titleField", "timeline.titleField", _ => true, ""),
                ["colorField"] = Field(t, "colorField", "timeline.colorField", k => ViewLayouts.IsColorField(schema, k), "برای رنگ مناسب نیست؛ فیلد فهرستی یا گزینه‌ای انتخاب کنید."),
            };
        }
    }
}

/// <summary>Layouts of a view and the fields each may use (shared by <see cref="ViewStore"/> and <see cref="RecordQuery"/>).</summary>
public static class ViewLayouts
{
    public const string Table = "table";
    public const string Board = "board";
    public const string Calendar = "calendar";
    public const string Timeline = "timeline";

    public static readonly string[] All = [Table, Board, Calendar, Timeline];

    public static string Label(string layout) => layout switch
    {
        Board => "بورد",
        Calendar => "تقویم",
        Timeline => "زمان‌بندی",
        _ => "جدول",
    };

    /// <summary>Columns of a board: a choice, a person or a unit (moving a card sets it), the status or the owner.</summary>
    public static bool IsBoardField(ParsedSchema schema, string key) =>
        key is "$status" or "$owner" || schema.Field(key)?.Type is "select" or "radio" or "user" or "orgUnit";

    /// <summary>Swimlanes and timeline rows: one comparable value per record.</summary>
    public static bool IsLaneField(ParsedSchema schema, string key) =>
        key is "$status" or "$owner" or "$createdBy" or "$orgUnit"
        || schema.Field(key) is { Multiple: false, Type: "select" or "radio" or "checkbox" or "switch" or "user" or "group" or "orgUnit" or "lookup" };

    public static bool IsDateField(ParsedSchema schema, string key) =>
        key is "$createdAt" or "$updatedAt" or "$resolvedAt" || schema.Field(key)?.Type is "date" or "datetime";

    public static bool IsColorField(ParsedSchema schema, string key) =>
        key is "$status" || schema.Field(key)?.Type is "select" or "radio";

    /// <summary>Whether a configured column value can be a value of the board field.</summary>
    public static bool ColumnValueFits(ParsedSchema schema, string key, string value)
    {
        if (key == "$status") return SystemFields.StatusLabels.ContainsKey(value);
        if (key == "$owner") return Guid.TryParse(value, out _);
        var f = schema.Field(key);
        return f?.Type switch
        {
            "select" or "radio" => !f.HasStaticOptions || f.Options!.Any(o => o.Value == value),
            "user" or "orgUnit" => Guid.TryParse(value, out _),
            _ => false,
        };
    }
}
