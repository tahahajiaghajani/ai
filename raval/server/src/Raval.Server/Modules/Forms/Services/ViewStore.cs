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
/// Saved list views: columns, a condition filter, sort, group by and page size. Personal views (owner = the person)
/// need only to see the form; shared views (owner null) are managed by list designers (ManageLists).
/// Definition: { columns: string[], filter: Condition|null, sort: [{field, dir}], groupBy: string|null, pageSize: number }.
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
        var id = Guid.CreateVersion7();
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
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return def;
    }

    public static object Json(ViewRow v) => new { v.Id, v.Name, shared = v.OwnerId is null, v.OwnerId, v.Definition, v.IsDefault, v.CreatedAt };
}
