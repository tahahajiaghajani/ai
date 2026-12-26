using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms;

/// <summary>A schema to lint; <paramref name="FormId"/> the form it is a draft of (its checks over itself).</summary>
public sealed record LintRequest(JsonNode? Schema, Guid? FormId = null);
/// <summary>/validate: <paramref name="FormVersion"/> is the form version the page edits the record on (RecordInput.FormVersion).</summary>
public sealed record ValidateRequest(JsonObject? Data, string? Status, Guid? RecordId, int? FormVersion = null);
public sealed record QueryRequest(JsonNode? Filter, string? Q, string? Sort, int? Page, int? PageSize, Guid? ViewId, string? Status, string? GroupBy, bool? Deleted, bool? Mine,
    string? Rql = null, GroupQuery? Group = null, WindowQuery? Window = null);

/// <summary>/api/forms: forms, versions, records, history, comments, views, export/import and AI helpers.</summary>
public static class FormEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/forms", "forms");
        MapForms(g);
        MapRecords(g);
        MapViews(g);
        MapData(g);
    }

    private static async Task<FormRow> Visible(FormStore forms, UserContext who, Guid id, CancellationToken ct, Perm need = Perm.BrowseStructure)
    {
        var form = await forms.Require(id, ct);
        var p = await forms.Perms(who, form, ct);
        if (!p.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        if (!p.Has(need)) throw ApiException.Forbidden();
        return form;
    }

    private static JsonNode? ParseFilter(string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;
        try { return JsonNode.Parse(filter); }
        catch (JsonException) { throw ApiException.BadRequest("فیلتر باید JSON باشد."); }
    }

    // ================================================================== forms

    private static void MapForms(RouteGroupBuilder g)
    {
        g.MapGet("/", async (Guid? workspaceId, string? q, string? kind, bool? published, UserContext who, FormStore forms, CancellationToken ct) =>
            Results.Ok((await forms.Visible(who, workspaceId, q, kind, published == true, ct)).Select(x => FormStore.Summary(x.Form, x.Perms))));

        // «فرم‌های من»: forms the person may submit, their drafts and latest submissions
        g.MapGet("/mine", async (UserContext who, FormStore forms, RecordSecurity security, Db db, CancellationToken ct) =>
        {
            who.Require();
            var visible = await forms.Visible(who, null, null, null, false, ct);
            var submit = visible.Where(x => x.Form.CurrentVersion is not null && x.Perms.Has(Perm.AddItems)
                                            && (x.Form.LiveSettings.ItemEdit != "none" || x.Perms.Has(Perm.ManageLists))).ToList();
            // the forms everyone fills here first (an assignment in force lets everyone add records, and they are added on the
            // form's page, not only through a process: the organisation's own requests, suggestions …), then by title — the
            // home page's widget shows the first few, also to whoever may fill or manage many more
            var everyones = (await db.Query<Guid>("""
                select s.id from iam.securables s
                join iam.role_assignments ra on ra.securable_id = s.acl_id
                join iam.permission_levels pl on pl.id = ra.permission_level_id
                where s.id = any(@ids) and ra.principal_type = 'everyone' and ra.effect = 'allow' and ra.condition is null
                  and (pl.permissions & @add) <> 0
                  and (ra.valid_from is null or ra.valid_from <= now()) and (ra.valid_to is null or ra.valid_to > now())
                """, new { ids = submit.Select(x => x.Form.SecurableId).ToArray(), add = (long)Perm.AddItems }, ct)).ToHashSet();
            submit = [.. submit.OrderBy(x => everyones.Contains(x.Form.SecurableId) && x.Form.LiveSettings.ItemEdit != "none" ? 0 : 1)];
            var allowed = visible.ToDictionary(x => x.Form.Id, x => x.Form);
            var mine = await db.Rows("""
                select r.id, r.form_id, f.key as form_key, f.title as form_title, f.kind as form_kind, r.number, r.title, r.status,
                       r.created_at, r.updated_at, r.submitted_at
                from forms.records r join forms.forms f on f.id = r.form_id and f.deleted_at is null
                where r.owner_id = @me and r.deleted_at is null
                order by r.updated_at desc, r.id desc limit 200
                """, new { me = who.Id }, ct);
            // owning a record is not reading it: unique permissions, deny assignments or a revoked right may hide it now
            var readable = new HashSet<Guid>();
            foreach (var g in mine.GroupBy(r => Guid.TryParse(J.Text(r["formId"]), out var fid) ? fid : Guid.Empty))
            {
                if (!allowed.TryGetValue(g.Key, out var form)) continue;
                var args = new DynamicParameters();
                args.Add("ids", g.Select(r => Guid.Parse(J.Text(r["id"])!)).ToArray());
                var pred = await security.Predicate(who, form, (await forms.Current(form, ct)).Parsed, Perm.ViewItems, args, ct);
                readable.UnionWith(await db.Query<Guid>($"select r.id from forms.records r {RecordSecurity.Join} where r.id = any(@ids) and {pred}", args, ct));
            }
            mine = mine.Where(r => Guid.TryParse(J.Text(r["id"]), out var id) && readable.Contains(id)).ToList();
            return Results.Ok(new
            {
                forms = submit.Select(x => FormStore.Summary(x.Form, x.Perms)),
                drafts = mine.Where(r => J.Text(r["status"]) == "draft").Take(50),
                recent = mine.Where(r => J.Text(r["status"]) != "draft").Take(30),
            });
        });

        g.MapPost("/", async (FormInput input, UserContext who, FormStore forms, CancellationToken ct) =>
            Results.Ok(new { id = await forms.Create(who, input, ct) }));

        g.MapPost("/lint", async (LintRequest req, UserContext who, FormStore forms, AccessService access, CancellationToken ct) =>
        {
            who.Require();
            // the form is read for its designer only (what its older versions made sensitive)
            var self = req.FormId is { } fid && await forms.Get(fid, ct) is { } f && await access.Has(who, f.SecurableId, Perm.ManageLists, ct) ? f : null;
            return Results.Ok(new { issues = await forms.Lint(req.Schema, ct, self) });
        });

        g.MapPost("/ai/generate", async (GenerateInput input, UserContext who, FormAi ai, CancellationToken ct) =>
            Results.Ok(await ai.Generate(who, input, ct))).RequireRateLimiting(HeavyWork.Drafts);

        g.MapGet("/by-key/{key}", async (string key, int? version, UserContext who, FormStore forms, RecordSecurity security, CancellationToken ct) =>
        {
            var form = await forms.GetByKey(key, ct) ?? throw ApiException.NotFound("فرم پیدا نشد.");
            var p = await forms.Perms(who, form, ct);
            if (!p.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
            var v = version ?? form.CurrentVersion ?? throw ApiException.NotFound("این فرم هنوز منتشر نشده است.");
            var s = await forms.Version(form.Id, v, ct) ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
            var canSubmit = p.Has(Perm.AddItems) && (form.LiveSettings.ItemEdit != "none" || p.Has(Perm.ManageLists)) && v == form.CurrentVersion
                            && form.WorkspaceArchivedAt is null;
            return Results.Ok(new
            {
                form = FormStore.Summary(form, p),
                version = v,
                // the workflow's who, conditions and actions are its designers' (WorkflowDef.ForReaders)
                schema = p.Has(Perm.ManageLists) ? s.Raw : WorkflowDef.ForReaders(s.Raw),
                fieldAccess = await security.FieldAccess(who, s.Parsed, ct),
                canSubmit,
                allowDraft = form.LiveSettings.AllowDraft,
            });
        });

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, FormStore forms, Db db, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var p = await forms.Perms(who, form, ct);
            var design = p.Has(Perm.ManageLists);
            var versions = await db.Scalar<int>("select count(*) from forms.form_versions where form_id = @id", new { id }, ct);
            var published = form.CurrentVersion is { } v ? (await forms.Version(id, v, ct))?.Raw : null;
            if (published is not null && !design) published = WorkflowDef.ForReaders(published);
            return Results.Ok(new
            {
                form = FormStore.Summary(form, p),
                draftSchema = design ? form.DraftSchema : null,
                draftRev = design ? form.DraftRev : (int?)null,
                schema = published,
                settings = form.Settings,
                versions,
                draftChanged = design && published is not null && !JsonNode.DeepEquals(published, form.DraftSchema),
            });
        });

        g.MapPut("/{id:guid}", async (Guid id, FormUpdate input, UserContext who, FormStore forms, CancellationToken ct) =>
            Results.Ok(new { rev = await forms.Update(who, id, input, ct) }));

        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, FormStore forms, CancellationToken ct) =>
        {
            await forms.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/publish", async (Guid id, PublishInput? input, UserContext who, FormStore forms, CancellationToken ct) =>
            Results.Ok(new { version = await forms.Publish(who, id, input?.Note, ct) }));

        g.MapGet("/{id:guid}/versions", async (Guid id, UserContext who, FormStore forms, Db db, CancellationToken ct) =>
        {
            await Visible(forms, who, id, ct);
            return Results.Ok(await db.Rows("""
                select v.version, v.published_at, v.published_by, u.display_name as published_by_name, v.note,
                       jsonb_array_length(coalesce(v.schema->'components', '[]'::jsonb)) as components
                from forms.form_versions v left join iam.users u on u.id = v.published_by
                where v.form_id = @id order by v.version desc
                """, new { id }, ct));
        });

        g.MapGet("/{id:guid}/schema", async (Guid id, string? version, UserContext who, FormStore forms, RecordSecurity security, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            JsonObject raw;
            ParsedSchema parsed;
            int? v;
            if (version == "draft")
            {
                var p = await forms.Perms(who, form, ct);
                if (!p.Has(Perm.ManageLists)) throw ApiException.Forbidden("پیش‌نویس فقط برای طراحان فرم است.");
                (raw, parsed, v) = (form.DraftSchema, ParsedSchema.Parse(form.DraftSchema), null);
            }
            else
            {
                v = int.TryParse(version, out var n) ? n : form.CurrentVersion ?? throw ApiException.NotFound("این فرم هنوز منتشر نشده است.");
                var s = await forms.Version(id, v.Value, ct) ?? throw ApiException.NotFound("نسخه پیدا نشد.");
                (raw, parsed) = (s.Raw, s.Parsed);
                if (!(await forms.Perms(who, form, ct)).Has(Perm.ManageLists)) raw = WorkflowDef.ForReaders(raw);
            }
            return Results.Ok(new { formId = id, form.Key, form.Title, version = v, schema = raw, fieldAccess = await security.FieldAccess(who, parsed, ct) });
        });

        g.MapPost("/{id:guid}/versions/{version:int}/restore", async (Guid id, int version, UserContext who, FormStore forms, CancellationToken ct) =>
            Results.Ok(new { rev = await forms.RestoreVersion(who, id, version, ct) }));

        // fields for filters, columns, row filters (PermissionsPanel) and lookups: current schema + system columns
        g.MapGet("/{id:guid}/fields", async (Guid id, UserContext who, FormStore forms, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var p = await forms.Perms(who, form, ct);
            var schema = (await forms.Current(form, ct)).Parsed;
            var fields = schema.Fields.Select(f => new
            {
                f.Key, f.Label, f.Type, f.Sensitive, system = false,
                filterable = !f.Sensitive || p.Has(Perm.ViewSensitive),
                options = f.Options?.Select(o => new { value = o.Value, label = o.Label }),
            }).ToList<object>();
            fields.AddRange(SystemFields.All.Select(s => new
            {
                s.Key, s.Label, s.Type, Sensitive = false, system = true, filterable = true,
                options = s.Key == "$status" ? SystemFields.StatusLabels.Select(x => new { value = x.Key, label = x.Value }) : null,
            }));
            return Results.Ok(fields);
        });

        g.MapGet("/{id:guid}/indexes", async (Guid id, UserContext who, FormStore forms, Db db, CancellationToken ct) =>
        {
            await Visible(forms, who, id, ct, Perm.ManageLists);
            return Results.Ok(await db.Rows("select field_key, index_name, status, error, updated_at from forms.field_indexes where form_id = @id order by field_key", new { id }, ct));
        });

        // options of a lookup / choice field from another form (security-trimmed); field "grid.column" for grid columns
        g.MapGet("/{id:guid}/options/{field}", async (Guid id, string field, string? q, string? depends, string? values, string? version, int? limit,
            UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            ParsedSchema schema;
            if (version == "draft")
            {
                if (!(await forms.Perms(who, form, ct)).Has(Perm.ManageLists)) throw ApiException.Forbidden();
                schema = ParsedSchema.Parse(form.DraftSchema);
            }
            else if (int.TryParse(version, out var v) && await forms.Version(id, v, ct) is { } s) schema = s.Parsed;
            else schema = (await forms.Current(form, ct)).Parsed;
            var parts = field.Split('.', 2);
            var f = schema.Field(parts[0]);
            if (f is not null && parts.Length > 1) f = f.Components?.FirstOrDefault(c => c.Key == parts[1]);
            if (f?.OptionsSource is not { } src) throw ApiException.NotFound("این فیلد منبع گزینه ندارد.");
            var list = values is { Length: > 0 }
                ? await records.SourceOptions(null, null, who, src, values.Split(',', StringSplitOptions.RemoveEmptyEntries), depends, null, 0, ct)
                : await records.SourceOptions(null, null, who, src, null, depends, q, Math.Clamp(limit ?? 50, 1, 200), ct);
            if (list is null) throw ApiException.NotFound("فهرست مرجع در دسترس نیست.");
            return Results.Ok(list.Select(o => new { value = o.Value, label = o.Label, recordId = o.RecordId }));
        });

        // what choosing a record in a lookup gives the form — the fields it fills and the columns lookupValue reads — as the
        // person may read that record (the save takes the same values on the server)
        g.MapGet("/{id:guid}/pick/{field}", async (Guid id, string field, string? value, string? depends, string? version,
            UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.Pick(who, form, field, value ?? "", depends, version, ct));
        });

        g.MapGet("/{id:guid}/suggest", async (Guid id, string field, string? q, string? scope, int? limit, UserContext who, FormStore forms, RecordQuery query, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await query.Suggest(who, form, field, q, scope == "mine" ? "mine" : "all", limit ?? 8, ct));
        });

        // server-side check of data without saving (same pipeline as saving, nothing written; data as the person may read it)
        g.MapPost("/{id:guid}/validate", async (Guid id, ValidateRequest req, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var (errors, data) = await records.Check(who, form, req.RecordId, req.Data ?? new JsonObject(), req.Status, ct, req.FormVersion);
            return Results.Ok(new { valid = errors.Count == 0, errors, data });
        });
    }

    // ================================================================== records

    private static ListQuery ToQuery(QueryRequest r) => new(r.Filter, r.Q, r.Sort, r.Page ?? 1, r.PageSize, r.ViewId, r.Status, r.GroupBy, r.Deleted == true, r.Mine == true, r.Rql,
        r.Group, r.Window);

    private static void MapRecords(RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/records", async (Guid id, string? filter, string? q, string? sort, int? page, int? pageSize, Guid? viewId, string? status,
            string? groupBy, bool? deleted, bool? mine, string? rql, UserContext who, FormStore forms, RecordQuery query, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await query.List(who, form, new ListQuery(ParseFilter(filter), q, sort, page ?? 1, pageSize, viewId, status, groupBy, deleted == true, mine == true, rql), ct));
        });

        g.MapPost("/{id:guid}/records/query", async (Guid id, QueryRequest req, UserContext who, FormStore forms, RecordQuery query, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await query.List(who, form, ToQuery(req), ct));
        });

        g.MapPost("/{id:guid}/records", async (Guid id, RecordInput input, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var r = await records.SaveFromApi(who, form, null, input, ct);
            return Results.Ok(new { id = r.RecordId, number = r.Number, version = r.Version });
        });

        g.MapGet("/{id:guid}/records/{rid:guid}", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.View(who, form, rid, ct));
        });

        g.MapPut("/{id:guid}/records/{rid:guid}", async (Guid id, Guid rid, RecordInput input, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.Readable(who, form, rid, ct: ct);
            var r = await records.SaveFromApi(who, form, rid, input, ct);
            return Results.Ok(new { id = r.RecordId, number = r.Number, version = r.Version });
        });

        // a few values from a board, calendar or timeline (RecordPatch): validated whole, 409 with the current version when stale
        g.MapPatch("/{id:guid}/records/{rid:guid}", async (Guid id, Guid rid, RecordPatchInput input, UserContext who, FormStore forms, RecordPatch patch, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await patch.Apply(who, form, rid, input, ct));
        });

        g.MapDelete("/{id:guid}/records/{rid:guid}", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.Delete(who, form, rid, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/records/{rid:guid}/restore", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.Restore(who, form, rid, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/{id:guid}/records/{rid:guid}/history", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.History(who, form, rid, ct));
        });

        // records of other forms (or of this one) whose lookups point to this record, per form and field; ?form=&field= one
        // group, a page of it
        g.MapGet("/{id:guid}/records/{rid:guid}/related", async (Guid id, Guid rid, Guid? form, string? field, int? page, int? pageSize,
            UserContext who, FormStore forms, RelatedRecords related, CancellationToken ct) =>
        {
            var f = await Visible(forms, who, id, ct);
            return Results.Ok(await related.List(who, f, rid, form, string.IsNullOrWhiteSpace(field) ? null : field, page ?? 1, pageSize, ct));
        });

        g.MapGet("/{id:guid}/records/{rid:guid}/comments", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.Comments(who, form, rid, ct));
        });

        g.MapPost("/{id:guid}/records/{rid:guid}/comments", async (Guid id, Guid rid, CommentInput input, UserContext who, FormStore forms, RecordStore records,
            Notifier notifier, Collaboration collab, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            // @mentions of people, groups and units (refused unless they can read the comment) and watchers: Collaboration
            return Results.Ok(new { id = await records.AddComment(who, form, rid, input, ct, (tx, w) => collab.Commented(tx, who, form, w, notifier, ct)) });
        });

        // the author changes the text of a comment within the edit window (FormsSettings.CommentEditMinutes)
        g.MapPut("/{id:guid}/records/{rid:guid}/comments/{cid:guid}", async (Guid id, Guid rid, Guid cid, CommentEditInput input, UserContext who, FormStore forms,
            RecordStore records, Notifier notifier, Collaboration collab, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.EditComment(who, form, rid, cid, input, ct, (tx, w) => collab.Commented(tx, who, form, w, notifier, ct));
            return Results.Ok(new { ok = true });
        });

        // the texts the edits of a comment replaced, newest first
        g.MapGet("/{id:guid}/records/{rid:guid}/comments/{cid:guid}/edits", async (Guid id, Guid rid, Guid cid, UserContext who, FormStore forms, RecordStore records,
            CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.CommentEdits(who, form, rid, cid, ct));
        });

        g.MapDelete("/{id:guid}/records/{rid:guid}/comments/{cid:guid}", async (Guid id, Guid rid, Guid cid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.DeleteComment(who, form, rid, cid, ct);
            return Results.Ok(new { ok = true });
        });

        // ---- files attached without a file field (the «پیوست‌ها» tab) and the files of comments: uploaded through /api/files
        g.MapGet("/{id:guid}/records/{rid:guid}/attachments", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await records.Attachments(who, form, rid, ct));
        });

        g.MapPost("/{id:guid}/records/{rid:guid}/attachments", async (Guid id, Guid rid, AttachInput input, UserContext who, FormStore forms, RecordStore records,
            CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(new { attached = await records.Attach(who, form, rid, input, ct) });
        });

        g.MapDelete("/{id:guid}/records/{rid:guid}/attachments/{aid:guid}", async (Guid id, Guid rid, Guid aid, UserContext who, FormStore forms, RecordStore records,
            CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await records.Detach(who, form, rid, aid, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/records/{rid:guid}/securable", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(new { securableId = await records.EnsureSecurable(who, form, rid, ct) });
        });
    }

    // ================================================================== views

    private static void MapViews(RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/views", async (Guid id, UserContext who, FormStore forms, ViewStore views, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok((await views.List(who, form, ct)).Select(ViewStore.Json));
        });
        g.MapPost("/{id:guid}/views", async (Guid id, ViewInput input, UserContext who, FormStore forms, ViewStore views, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(new { id = await views.Create(who, form, input, ct) });
        });
        g.MapPut("/{id:guid}/views/{vid:guid}", async (Guid id, Guid vid, ViewInput input, UserContext who, FormStore forms, ViewStore views, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await views.Update(who, form, vid, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}/views/{vid:guid}", async (Guid id, Guid vid, UserContext who, FormStore forms, ViewStore views, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            await views.Delete(who, form, vid, ct);
            return Results.Ok(new { ok = true });
        });
    }

    // ================================================================== export, import, AI

    private static void MapData(RouteGroupBuilder g)
    {
        g.MapGet("/{id:guid}/export", async (Guid id, string? format, string? filter, string? q, string? sort, Guid? viewId, string? status, bool? mine, string? rql,
            UserContext who, FormStore forms, ExcelIo excel, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var (bytes, name, type) = await excel.Export(who, form, new ListQuery(ParseFilter(filter), q, sort, 1, null, viewId, status, null, false, mine == true, rql), format, ct);
            return Results.File(bytes, type, name);
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapGet("/{id:guid}/import/template", async (Guid id, UserContext who, FormStore forms, ExcelIo excel, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            var (bytes, name, type) = await excel.Template(who, form, ct);
            return Results.File(bytes, type, name);
        });

        g.MapPost("/{id:guid}/import/preview", async (Guid id, ImportPreviewInput input, UserContext who, FormStore forms, ExcelIo excel, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await excel.Preview(who, form, input, ct));
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapPost("/{id:guid}/import", async (Guid id, ImportInput input, UserContext who, FormStore forms, ExcelIo excel, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await excel.Import(who, form, input, ct));
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapPost("/{id:guid}/ai/extract", async (Guid id, ExtractInput input, UserContext who, FormStore forms, FormAi ai, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            return Results.Ok(await ai.Extract(who, form, input, ct));
        });
    }
}
