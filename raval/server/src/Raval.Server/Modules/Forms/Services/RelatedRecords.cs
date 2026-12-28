using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// The records that point to a record through a lookup (of one record or of several): per form and lookup field, the
/// records the person may read, listed through the records list's own trimming (<see cref="RecordQuery"/> with
/// <see cref="RefersTo"/>: the form's visibility predicate, row filters, field access and sensitive fields) — a form the
/// person may not browse, or a lookup field hidden from them or sensitive for them, gives nothing. The record itself must
/// be readable (404 otherwise). The query is served by the index on <c>forms.lookup_refs(data)</c> (migration 0160).
/// </summary>
public sealed class RelatedRecords(Db db, FormStore forms, RecordStore records, RecordQuery query, AccessService access)
{
    public const int DefaultPageSize = 10;

    public async Task<JsonObject> List(UserContext who, FormRow form, Guid recordId, Guid? onlyForm, string? onlyField, int page, int? pageSize,
        CancellationToken ct = default)
    {
        who.Require();
        await records.Readable(who, form, recordId, ct: ct);
        var size = Math.Clamp(pageSize ?? DefaultPageSize, 1, 100);
        // forms whose published version has a lookup to this form (in sections, columns and tabs alike)
        var candidates = await db.Query<FormRow>($"""
            select {FormStore.Columns} from forms.forms f join core.workspaces w on w.id = f.workspace_id
            where f.deleted_at is null and f.current_version is not null
              and (@only::uuid is null or f.id = @only)
              and exists (select 1 from forms.form_versions v where v.form_id = f.id and v.version = f.current_version
                and jsonb_path_exists(v.schema, '$.** ? (@.type == "lookup" && @.optionsSource.formKey == $key)', jsonb_build_object('key', @key::text)))
            order by f.title, f.id
            """, new { key = form.Key, only = onlyForm }, ct);
        await access.Warm(candidates.Select(f => f.SecurableId), ct);
        var groups = new JsonArray();
        foreach (var source in candidates)
        {
            if (!(await access.Effective(who, source.SecurableId, ct)).Has(Perm.BrowseStructure)) continue;
            var schema = (await forms.Current(source, ct)).Parsed;
            foreach (var field in schema.Fields.Where(f => f.Type == "lookup" && f.OptionsSource?.FormKey == form.Key && (onlyField is null || f.Key == onlyField)))
            {
                var list = await query.List(who, source, new ListQuery(Page: Math.Max(1, page), PageSize: size, Rql: "", Refers: new RefersTo(field.Key, recordId)), ct);
                var total = list["total"]?.GetValue<long>() ?? 0;
                if (total == 0 && onlyForm is null) continue;
                groups.Add(new JsonObject
                {
                    ["formId"] = source.Id.ToString(),
                    ["formKey"] = source.Key,
                    ["formTitle"] = source.Title,
                    ["field"] = field.Key,
                    ["fieldLabel"] = field.Label,
                    ["multiple"] = field.Multiple,
                    ["total"] = total,
                    ["page"] = list["page"]?.DeepClone(),
                    ["pageSize"] = size,
                    ["items"] = new JsonArray((list["items"] as JsonArray ?? []).OfType<JsonObject>().Select(i => (JsonNode?)new JsonObject
                    {
                        ["id"] = i["id"]?.DeepClone(),
                        ["number"] = i["number"]?.DeepClone(),
                        ["title"] = i["title"]?.DeepClone(),
                        ["status"] = i["status"]?.DeepClone(),
                        ["createdAt"] = i["createdAt"]?.DeepClone(),
                        ["updatedAt"] = i["updatedAt"]?.DeepClone(),
                    }).ToArray()),
                });
            }
        }
        return new JsonObject { ["groups"] = groups };
    }
}
