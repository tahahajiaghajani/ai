using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Modules.Documents;

/// <summary>
/// Which documents a person may read, as SQL that runs inside every list, count, search and retrieval query
/// (security trimming in the query, never top-k then filter). Aliases: d = docs.documents, l = docs.libraries,
/// ls = the library's securable, ds = the document's scope securable (its own or its nearest folder's), vis.vid = the
/// version the person sees.
/// <list type="bullet">
/// <item>Documents whose effective ACL is the library's: the library's item rights (<c>AccessService.Rows</c>: all, or
/// the row filters of the granting assignments compiled with <c>ConditionSql</c>).</item>
/// <item>Documents under unique permissions (own securable or a folder's): the ACL roots where the person holds the
/// right (<c>AccessService.AclIdsWith</c>).</item>
/// <item>Content approval: readers see the last published version; people who can edit or approve (and the author of
/// the current version) see the current draft or pending version.</item>
/// </list>
/// </summary>
public sealed class ReadScope
{
    public required Guid UserId { get; init; }
    public required bool Bypass { get; init; }
    public Guid[] AllLibs { get; init; } = [];
    public List<(Guid Lib, string Sql)> Filtered { get; init; } = [];
    public Guid[] DraftLibs { get; init; } = [];
    public Guid[] Acls { get; init; } = [];
    public Guid[] DraftAcls { get; init; } = [];
    /// <summary>Answers only: libraries whose AI switch is on (null = no restriction).</summary>
    public Guid[]? AiLibs { get; init; }
    public DynamicParameters FilterArgs { get; init; } = new();

    public bool Empty => !Bypass && AllLibs.Length == 0 && Filtered.Count == 0 && Acls.Length == 0;

    private const string SameAcl = "(ds.id is null or ds.acl_id = ls.acl_id)";
    private const string OwnAcl = "(ds.id is not null and ds.acl_id <> ls.acl_id)";

    /// <summary>The draft-visibility condition (true → the person sees the current version).</summary>
    public string DraftSql =>
        $"(@rs_bypass or ({SameAcl} and l.id = any(@rs_dlibs)) or ({OwnAcl} and ds.acl_id = any(@rs_dacls))" +
        " or exists (select 1 from docs.document_versions cv where cv.id = d.current_version_id and cv.created_by = @rs_uid))";

    /// <summary>Joins after "from docs.documents d".</summary>
    public string Joins =>
        "join docs.libraries l on l.id = d.library_id join iam.securables ls on ls.id = l.securable_id " +
        "left join iam.securables ds on ds.id = d.scope_securable_id " +
        $"cross join lateral (select case when {DraftSql} then d.current_version_id else d.published_version_id end as vid) vis";

    /// <summary>Read permission (without the deleted/visible-version conditions).</summary>
    public string AccessSql
    {
        get
        {
            var lib = new StringBuilder("l.id = any(@rs_all)");
            foreach (var (_, sql) in Filtered) lib.Append(" or ").Append(sql);
            var ai = AiLibs is null ? "" : " and l.id = any(@rs_ai)";
            return $"((@rs_bypass or ({SameAcl} and ({lib})) or ({OwnAcl} and ds.acl_id = any(@rs_acls))){ai})";
        }
    }

    /// <summary>Visible, not deleted documents.</summary>
    public string Where => $"(d.deleted_at is null and l.deleted_at is null and vis.vid is not null and {AccessSql})";

    public DynamicParameters Args(object? extra = null)
    {
        var p = new DynamicParameters();
        p.AddDynamicParams(FilterArgs);
        p.Add("rs_bypass", Bypass);
        p.Add("rs_uid", UserId);
        p.Add("rs_all", AllLibs);
        p.Add("rs_dlibs", DraftLibs);
        p.Add("rs_acls", Acls);
        p.Add("rs_dacls", DraftAcls);
        if (AiLibs is not null) p.Add("rs_ai", AiLibs);
        if (extra is not null) p.AddDynamicParams(extra);
        return p;
    }
}

public sealed class DocAccess(Db db, AccessService access, SettingsService settings)
{
    /// <summary>System work, or a system administrator while separation of duties is off: no trimming.</summary>
    public async Task<bool> Bypass(UserContext who, CancellationToken ct = default)
    {
        if (who.IsSystem) return true;
        if (who.User is null) return false;
        var p = await access.Principals(who.User.Id, ct);
        return p.Active && p.IsSystemAdmin && !(await settings.Get<SecuritySettings>(ct)).SeparationOfDuties;
    }

    public async Task<List<LibraryRow>> Libraries(Guid? workspaceId = null, IReadOnlyCollection<Guid>? ids = null, CancellationToken ct = default) =>
        (await db.Query<LibraryRow>("""
            select * from docs.libraries
            where deleted_at is null and (@ws::uuid is null or workspace_id = @ws) and (@ids::uuid[] is null or id = any(@ids))
            order by name
            """, new { ws = workspaceId, ids = ids?.ToArray() }, ct)).ToList();

    /// <summary>The read scope of a person over <paramref name="libraries"/>. Documents under unique permissions are
    /// decided by their ACL wherever they are; callers restrict the libraries in their own WHERE clause. With
    /// <paramref name="forAi"/> only libraries with the AI switch on and the «استفاده از هوش مصنوعی» right count.</summary>
    public async Task<ReadScope> Scope(UserContext who, IReadOnlyList<LibraryRow> libraries, bool forAi = false, CancellationToken ct = default)
    {
        var uid = who.User?.Id ?? Guid.Empty;
        var bypass = await Bypass(who, ct);
        Guid[]? aiLibs = forAi ? libraries.Where(l => l.Parsed.AiEnabled).Select(l => l.Id).ToArray() : null;
        if (bypass) return new ReadScope { UserId = uid, Bypass = true, AiLibs = aiLibs };
        if (who.User is null) return new ReadScope { UserId = uid, Bypass = false, AiLibs = aiLibs ?? [] };

        var all = new List<Guid>();
        var drafts = new List<Guid>();
        var filtered = new List<(Guid, string)>();
        var args = new DynamicParameters();
        var i = 0;
        foreach (var lib in libraries)
        {
            if (forAi && !lib.Parsed.AiEnabled) continue;
            var rows = await access.Rows(who, lib.SecurableId, Perm.ViewItems, ct);
            if (forAi && rows.Allowed && !await access.Has(who, lib.SecurableId, Perm.UseAi, ct)) rows = RowAccess.None;
            if (rows.Allowed)
            {
                if (rows.All) all.Add(lib.Id);
                else
                {
                    var ctx = (rows.Principals ?? await access.Principals(uid, ct)).Context(who.Ip);
                    var parts = new List<string>();
                    foreach (var f in rows.Filters)
                    {
                        var compiler = new ConditionSql(name => Field(name, lib.Parsed), ctx, args, $"rf{i++}_");
                        parts.Add(compiler.Compile(f));
                    }
                    var libParam = $"rl{i++}";
                    args.Add(libParam, lib.Id);
                    filtered.Add((lib.Id, $"(l.id = @{libParam} and ({string.Join(" or ", parts)}))"));
                }
            }
            if ((await access.Rows(who, lib.SecurableId, Perm.EditItems, ct)).All || (await access.Rows(who, lib.SecurableId, Perm.ApproveItems, ct)).All)
                drafts.Add(lib.Id);
        }
        var acls = await access.AclIdsWith(who, forAi ? Perm.ViewItems | Perm.UseAi : Perm.ViewItems, ct);
        var draftAcls = await access.AclIdsWith(who, Perm.EditItems, ct);
        draftAcls.UnionWith(await access.AclIdsWith(who, Perm.ApproveItems, ct));
        return new ReadScope
        {
            UserId = uid, Bypass = false, AllLibs = [.. all], Filtered = filtered, DraftLibs = [.. drafts],
            Acls = [.. acls], DraftAcls = [.. draftAcls], AiLibs = aiLibs, FilterArgs = args,
        };
    }

    /// <summary>Fields of a document as row filters and list views see them (built-in names and the library's columns).</summary>
    public static (string Sql, FieldKind Kind)? Field(string name, LibrarySettings s) => name switch
    {
        "name" => ("d.name", FieldKind.Text),
        "title" => ("d.title", FieldKind.Text),
        "createdBy" => ("d.created_by", FieldKind.Uuid),
        "createdAt" => ("d.created_at", FieldKind.Date),
        "updatedBy" => ("d.updated_by", FieldKind.Uuid),
        "updatedAt" => ("d.updated_at", FieldKind.Date),
        "tags" => ("d.tags", FieldKind.TextArray),
        "status" => ("d.status", FieldKind.Text),
        "contentType" => ("d.content_type", FieldKind.Text),
        "extension" => ("d.extension", FieldKind.Text),
        "size" => ("d.size", FieldKind.Number),
        "folderId" => ("d.folder_id", FieldKind.Uuid),
        _ => s.Columns.FirstOrDefault(c => c.Key == name) is { } col ? ColumnSql(col) : null,
    };

    /// <summary>A metadata column in SQL; people/groups/units are stored as {type, id, name} objects (PrincipalPicker).</summary>
    private static (string Sql, FieldKind Kind) ColumnSql(ColumnDef col)
    {
        var k = "'" + col.Key.Replace("'", "''") + "'";
        return col.Type switch
        {
            "user" or "group" or "orgUnit" => ($"core.try_uuid(d.metadata->{k}->>'id')", FieldKind.Uuid),
            "users" => ($"array(select core.try_uuid(e->>'id') from jsonb_array_elements(case when jsonb_typeof(d.metadata->{k}) = 'array' then d.metadata->{k} else '[]'::jsonb end) e)", FieldKind.UuidArray),
            _ => (ConditionSql.JsonField("d.metadata", col.Key, KindOf(col.Type)), KindOf(col.Type)),
        };
    }

    public static FieldKind KindOf(string type) => type switch
    {
        "number" or "currency" or "percent" or "rating" or "slider" => FieldKind.Number,
        "date" or "datetime" => FieldKind.Date,
        "checkbox" or "switch" => FieldKind.Bool,
        "user" or "group" or "orgUnit" => FieldKind.Uuid,
        "users" => FieldKind.UuidArray,
        "multiselect" or "checkboxes" => FieldKind.TextArray,
        _ => FieldKind.Text,
    };

    /// <summary>A document's field as the in-memory condition evaluator sees it (same values as <see cref="Field"/>).</summary>
    public static JsonNode? FieldValue(DocumentRow d, string name) => name switch
    {
        "name" => d.Name,
        "title" => d.Title,
        "createdBy" => d.CreatedBy?.ToString(),
        "createdAt" => d.CreatedAt.ToString("O"),
        "updatedBy" => d.UpdatedBy?.ToString(),
        "updatedAt" => d.UpdatedAt.ToString("O"),
        "tags" => new JsonArray(d.Tags.Select(t => (JsonNode?)t).ToArray()),
        "status" => d.Status,
        "contentType" => d.ContentType,
        "extension" => d.Extension,
        "size" => d.Size,
        "folderId" => d.FolderId?.ToString(),
        _ => d.Metadata?[name] switch
        {
            JsonObject o when o["id"] is not null => o["id"]!.DeepClone(),
            JsonArray a when a.All(x => x is JsonObject { } xo && xo["id"] is not null) => new JsonArray(a.Select(x => x!["id"]!.DeepClone()).ToArray()),
            var v => v?.DeepClone(),
        },
    };

    // ------------------------------------------------------------------------------------------ single items

    /// <summary>The securable whose ACL decides for the document: its own, its nearest folder's, or the library's.</summary>
    public static Guid EffectiveSecurable(DocumentRow d, LibraryRow lib) => d.ScopeSecurableId ?? lib.SecurableId;

    /// <summary>
    /// Does the person hold <paramref name="perm"/> (one bit) on the document? Under the library's ACL the item-level
    /// row filters of the granting assignments apply (as in the read scope); under unique permissions the item's ACL.
    /// </summary>
    public async Task<bool> Allows(UserContext who, DocumentRow d, LibraryRow lib, Perm perm, CancellationToken ct = default)
    {
        var eff = EffectiveSecurable(d, lib);
        var effAcl = (await access.Securable(eff, ct))?.AclId;
        var libAcl = (await access.Securable(lib.SecurableId, ct))?.AclId;
        if (effAcl is null || effAcl != libAcl) return await access.Has(who, eff, perm, ct);
        var rows = await access.Rows(who, lib.SecurableId, perm, ct);
        if (!rows.Allowed) return false;
        if (rows.All) return true;
        var ctx = (rows.Principals ?? await access.Principals(who.Id, ct)).Context(who.Ip);
        return rows.Filters.Any(f => ConditionEvaluator.Evaluate(f, n => FieldValue(d, n), ctx));
    }

    public async Task Demand(UserContext who, DocumentRow d, LibraryRow lib, Perm perm, CancellationToken ct = default, string? message = null)
    {
        who.Require();
        if (!await Allows(who, d, lib, perm, ct)) throw ApiException.Forbidden(message ?? "دسترسی لازم برای این کار را ندارید.");
    }

    /// <summary>Permission codes on a document (for the UI); row filters considered for the library's ACL.</summary>
    public async Task<List<string>> Codes(UserContext who, DocumentRow d, LibraryRow lib, CancellationToken ct = default)
    {
        var eff = EffectiveSecurable(d, lib);
        var perms = await access.Effective(who, eff, ct);
        var codes = new List<string>();
        foreach (var info in Perms.Catalog)
        {
            if (((long)info.Perm & Perms.GlobalMask) != 0 || !perms.Has(info.Perm)) continue;
            if ((info.Perm is Perm.ViewItems or Perm.EditItems or Perm.DeleteItems or Perm.ApproveItems or Perm.ExportData) && !await Allows(who, d, lib, info.Perm, ct)) continue;
            codes.Add(info.Code);
        }
        return codes;
    }

    /// <summary>The securable of a folder for decisions: its own, its nearest ancestor's, or the library's.</summary>
    public async Task<Guid> FolderSecurable(Guid? folderId, LibraryRow lib, CancellationToken ct = default)
    {
        if (folderId is null) return lib.SecurableId;
        return await db.Scalar<Guid?>("select docs.folder_scope(@folderId)", new { folderId }, ct) ?? lib.SecurableId;
    }

    /// <summary>Is the document visible to the person (same SQL as lists and search), and which version do they see?</summary>
    public async Task<Guid?> VisibleVersion(UserContext who, Guid documentId, LibraryRow lib, bool includeDeleted = false, CancellationToken ct = default)
    {
        var scope = await Scope(who, [lib], ct: ct);
        var where = includeDeleted ? $"(l.deleted_at is null and vis.vid is not null and {scope.AccessSql})" : scope.Where;
        return await db.Scalar<Guid?>($"select vis.vid from docs.documents d {scope.Joins} where d.id = @documentId and {where}",
            scope.Args(new { documentId }), ct);
    }

    /// <summary>Of <paramref name="documentIds"/>, those visible to the person (citations of stored answers).</summary>
    public async Task<HashSet<Guid>> VisibleDocuments(UserContext who, IReadOnlyCollection<Guid> documentIds, CancellationToken ct = default)
    {
        if (documentIds.Count == 0) return [];
        var libIds = (await db.Query<Guid>("select distinct library_id from docs.documents where id = any(@ids)", new { ids = documentIds.ToArray() }, ct)).ToList();
        var libs = await Libraries(ids: libIds, ct: ct);
        var scope = await Scope(who, libs, ct: ct);
        return (await db.Query<Guid>($"select d.id from docs.documents d {scope.Joins} where d.id = any(@ids) and {scope.Where}",
            scope.Args(new { ids = documentIds.ToArray() }), ct)).ToHashSet();
    }
}
