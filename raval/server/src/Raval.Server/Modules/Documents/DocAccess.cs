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
/// right (<c>AccessService.AclIdsWith</c>); where the granting assignments carry row filters (copied there when
/// inheritance was broken, or given on the folder), the filters apply as they do under the library's ACL.</item>
/// <item>Content approval: readers see the last published version; people who may edit or approve the document — with a
/// row filter on that right, where it admits the document itself (<see cref="DocAccess.Field"/>), as when they act on
/// it — and the author of the current version see the current draft or pending version, so a person publishes or
/// approves only a version they read (docs/spec/ACCESS.md).</item>
/// <item>Filters, sorts and the row filters of read rights read the version the person sees (<see cref="DocAccess.ReadField"/>):
/// a reader of the published version finds nothing by the status, size or time of a newer draft. Rights that change the
/// document (edit, delete, approve) decide on the document itself (<see cref="DocAccess.OnVersionRead"/>).</item>
/// </list>
/// </summary>
public sealed class ReadScope
{
    public required Guid UserId { get; init; }
    public required bool Bypass { get; init; }
    public Guid[] AllLibs { get; init; } = [];
    public List<(Guid Lib, string Sql)> Filtered { get; init; } = [];
    /// <summary>Libraries where the person sees every current draft or pending version (an unfiltered edit or approve right).</summary>
    public Guid[] DraftLibs { get; init; } = [];
    /// <summary>Libraries where the person sees the drafts their row-filtered edit or approve rights admit: (library, SQL
    /// over the document itself).</summary>
    public List<(Guid Lib, string Sql)> FilteredDrafts { get; init; } = [];
    public Guid[] Acls { get; init; } = [];
    /// <summary>Unique ACLs read only through row filters: (ACL root, SQL over the document).</summary>
    public List<(Guid Acl, string Sql)> FilteredAcls { get; init; } = [];
    public Guid[] DraftAcls { get; init; } = [];
    /// <summary>Unique ACLs whose drafts the person sees through row-filtered edit or approve rights: (ACL root, SQL over
    /// the document itself).</summary>
    public List<(Guid Acl, string Sql)> FilteredDraftAcls { get; init; } = [];
    /// <summary>Answers only: libraries whose AI is open to the person — the switch on, neither confidential nor secret,
    /// not off for them (null = no restriction).</summary>
    public Guid[]? AiLibs { get; init; }
    public DynamicParameters FilterArgs { get; init; } = new();

    public bool Empty => !Bypass && AllLibs.Length == 0 && Filtered.Count == 0 && Acls.Length == 0 && FilteredAcls.Count == 0;

    private const string SameAcl = "(ds.id is null or ds.acl_id = ls.acl_id)";
    private const string OwnAcl = "(ds.id is not null and ds.acl_id <> ls.acl_id)";

    /// <summary>The draft-visibility condition (true → the person sees the current version): bypass, an edit or approve
    /// right on the document itself (row filters over its own columns), or the author of the current version.</summary>
    public string DraftSql
    {
        get
        {
            var lib = new StringBuilder("l.id = any(@rs_dlibs)");
            foreach (var (_, sql) in FilteredDrafts) lib.Append(" or ").Append(sql);
            var own = new StringBuilder("ds.acl_id = any(@rs_dacls)");
            foreach (var (_, sql) in FilteredDraftAcls) own.Append(" or ").Append(sql);
            return $"(@rs_bypass or ({SameAcl} and ({lib})) or ({OwnAcl} and ({own}))" +
                " or exists (select 1 from docs.document_versions cv where cv.id = d.current_version_id and cv.created_by = @rs_uid))";
        }
    }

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
            var own = new StringBuilder("ds.acl_id = any(@rs_acls)");
            foreach (var (_, sql) in FilteredAcls) own.Append(" or ").Append(sql);
            var ai = AiLibs is null ? "" : " and l.id = any(@rs_ai)";
            return $"((@rs_bypass or ({SameAcl} and ({lib})) or ({OwnAcl} and ({own}))){ai})";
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

/// <summary>
/// The status, file type, size and last change of the version a person reads of a document, as lists show them and
/// filters, sorts and the row filters of read rights read them (<see cref="DocAccess.ReadField"/>): the document's own
/// columns (they describe its current version) when the person reads that, the version's own (its author and time) when
/// they read the published version while a newer draft or pending version waits, none when they read no version.
/// </summary>
public sealed record VersionFields(string? Status, long? Size, string? ContentType, DateTime? UpdatedAt, Guid? UpdatedBy)
{
    public static readonly VersionFields None = new(null, null, null, null, null);
    public static VersionFields Current(DocumentRow d) => new(d.Status, d.Size, d.ContentType, d.UpdatedAt, d.UpdatedBy);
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

    /// <summary>The libraries — of one workspace, or those named, or all. <paramref name="skipArchived"/>: none of an archived
    /// workspace, for what reaches across workspaces (the header search, a question asked of every library); a workspace's
    /// own pages and a scope that names its libraries, folders or documents read them still (docs/spec/MODULES.md).</summary>
    public async Task<List<LibraryRow>> Libraries(Guid? workspaceId = null, IReadOnlyCollection<Guid>? ids = null, bool skipArchived = false,
        CancellationToken ct = default) =>
        (await db.Query<LibraryRow>("""
            select * from docs.libraries l
            where l.deleted_at is null and (@ws::uuid is null or l.workspace_id = @ws) and (@ids::uuid[] is null or l.id = any(@ids))
              and not (@skipArchived and exists(select 1 from core.workspaces w where w.id = l.workspace_id and w.archived_at is not null))
            order by l.name
            """, new { ws = workspaceId, ids = ids?.ToArray(), skipArchived }, ct)).ToList();

    /// <summary>Why a library's documents may not reach a model for this person (null: they may): it is confidential or
    /// secret, its AI switch is off, or its AI is off for them (<see cref="LibrarySettings.AiExcluded"/>).</summary>
    public async Task<string?> AiRefusal(UserContext who, LibraryRow lib, CancellationToken ct = default)
    {
        var s = lib.Parsed;
        if (s.Closed) return "اسناد کتابخانه‌های محرمانه و سری به هوش مصنوعی داده نمی‌شوند.";
        if (!s.AiEnabled) return "هوش مصنوعی این کتابخانه خاموش است.";
        if (s.AiExcluded.Count > 0 && who.User is { } u && s.AiExcludes(await access.Principals(u.Id, ct))) return "هوش مصنوعی این کتابخانه برای شما خاموش است.";
        return null;
    }

    /// <summary>The read scope of a person over <paramref name="libraries"/>. Documents under unique permissions are
    /// decided by their ACL wherever they are; callers restrict the libraries in their own WHERE clause. With
    /// <paramref name="forAi"/> only libraries whose AI is open to the person (<see cref="AiRefusal"/>) and the
    /// «استفاده از هوش مصنوعی» right count — for system administrators too.</summary>
    public async Task<ReadScope> Scope(UserContext who, IReadOnlyList<LibraryRow> libraries, bool forAi = false, CancellationToken ct = default)
    {
        var uid = who.User?.Id ?? Guid.Empty;
        var bypass = await Bypass(who, ct);
        Guid[]? aiLibs = null;
        if (forAi)
        {
            var open = new List<Guid>();
            foreach (var l in libraries)
                if (await AiRefusal(who, l, ct) is null) open.Add(l.Id);
            aiLibs = [.. open];
        }
        if (bypass) return new ReadScope { UserId = uid, Bypass = true, AiLibs = aiLibs };
        if (who.User is null) return new ReadScope { UserId = uid, Bypass = false, AiLibs = aiLibs ?? [] };

        var all = new List<Guid>();
        var drafts = new List<Guid>();
        var filtered = new List<(Guid, string)>();
        var filteredDrafts = new List<(Guid, string)>();
        var args = new DynamicParameters();
        var i = 0;
        // the drafts and pending versions a person may change or approve, and so reads, where the edit or approve right
        // carries row filters: the filters read the document itself (Field), as when the person acts on it (Allows)
        async Task<string?> ChangeFilters(RowAccess edit, RowAccess approve, LibrarySettings s)
        {
            var parts = new List<string>();
            foreach (var rows in new[] { edit, approve })
            {
                if (!rows.Allowed) continue;
                var ctx = (rows.Principals ?? await access.Principals(uid, ct)).Context(who.Ip);
                foreach (var f in rows.Filters) parts.Add(new ConditionSql(name => Field(name, s), ctx, args, $"rd{i++}_").Compile(f));
            }
            return parts.Count == 0 ? null : string.Join(" or ", parts);
        }
        foreach (var lib in libraries)
        {
            if (aiLibs is not null && !aiLibs.Contains(lib.Id)) continue;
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
                        var compiler = new ConditionSql(name => ReadField(name, lib.Parsed), ctx, args, $"rf{i++}_");
                        parts.Add(compiler.Compile(f));
                    }
                    var libParam = $"rl{i++}";
                    args.Add(libParam, lib.Id);
                    filtered.Add((lib.Id, $"(l.id = @{libParam} and ({string.Join(" or ", parts)}))"));
                }
            }
            var edit = await access.Rows(who, lib.SecurableId, Perm.EditItems, ct);
            var approve = await access.Rows(who, lib.SecurableId, Perm.ApproveItems, ct);
            if (edit.All || approve.All) drafts.Add(lib.Id);
            else if (await ChangeFilters(edit, approve, lib.Parsed) is { } changes)
            {
                var libParam = $"rl{i++}";
                args.Add(libParam, lib.Id);
                filteredDrafts.Add((lib.Id, $"(l.id = @{libParam} and ({changes}))"));
            }
        }
        var acls = await access.AclIdsWith(who, forAi ? Perm.ViewItems | Perm.UseAi : Perm.ViewItems, ct);
        var draftAcls = await access.AclIdsWith(who, Perm.EditItems, ct);
        draftAcls.UnionWith(await access.AclIdsWith(who, Perm.ApproveItems, ct));
        // AclIdsWith does not look at row filters: unique ACLs where an assignment carries one (breaking inheritance
        // copies them, folders offer them) are decided like the library's ACL, so a filtered grant never reads every item
        var filteredAcls = new List<(Guid, string)>();
        var filteredDraftAcls = new List<(Guid, string)>();
        var withFilters = await AclsWithRowFilters([.. acls.Union(draftAcls)], ct);
        if (withFilters.Count > 0)
        {
            var known = libraries.ToDictionary(l => l.Id);
            var missing = withFilters.Values.Where(l => l is { } id && !known.ContainsKey(id)).Select(l => l!.Value).Distinct().ToList();
            if (missing.Count > 0) foreach (var l in await Libraries(ids: missing, ct: ct)) known[l.Id] = l;
            foreach (var (acl, libId) in withFilters)
            {
                var librarySettings = libId is { } li && known.TryGetValue(li, out var lr) ? lr.Parsed : new LibrarySettings();
                // every draft with the unfiltered right; with a filtered one those its filters admit, as for libraries
                if (draftAcls.Contains(acl))
                {
                    var edit = await access.Rows(who, acl, Perm.EditItems, ct);
                    var approve = await access.Rows(who, acl, Perm.ApproveItems, ct);
                    if (!edit.All && !approve.All)
                    {
                        draftAcls.Remove(acl);
                        if (await ChangeFilters(edit, approve, librarySettings) is { } changes)
                        {
                            var draftParam = $"rc{i++}";
                            args.Add(draftParam, acl);
                            filteredDraftAcls.Add((acl, $"(ds.acl_id = @{draftParam} and ({changes}))"));
                        }
                    }
                }
                if (!acls.Contains(acl)) continue;
                var rows = await access.Rows(who, acl, Perm.ViewItems, ct);
                if (forAi && rows.Allowed && !await access.Has(who, acl, Perm.UseAi, ct)) rows = RowAccess.None;
                if (rows.All) continue;
                acls.Remove(acl);
                if (!rows.Allowed) continue;
                var ctx = (rows.Principals ?? await access.Principals(uid, ct)).Context(who.Ip);
                var parts = new List<string>();
                foreach (var f in rows.Filters)
                {
                    var compiler = new ConditionSql(name => ReadField(name, librarySettings), ctx, args, $"ra{i++}_");
                    parts.Add(compiler.Compile(f));
                }
                var aclParam = $"rc{i++}";
                args.Add(aclParam, acl);
                filteredAcls.Add((acl, $"(ds.acl_id = @{aclParam} and ({string.Join(" or ", parts)}))"));
            }
        }
        return new ReadScope
        {
            UserId = uid, Bypass = false, AllLibs = [.. all], Filtered = filtered, DraftLibs = [.. drafts], FilteredDrafts = filteredDrafts,
            Acls = [.. acls], FilteredAcls = filteredAcls, DraftAcls = [.. draftAcls], FilteredDraftAcls = filteredDraftAcls,
            AiLibs = aiLibs, FilterArgs = args,
        };
    }

    /// <summary>Of <paramref name="aclIds"/>, the ACL roots with a row-filtered assignment, and the library of the
    /// folder or document that owns each (its columns are the filters' fields).</summary>
    private async Task<Dictionary<Guid, Guid?>> AclsWithRowFilters(Guid[] aclIds, CancellationToken ct)
    {
        if (aclIds.Length == 0) return [];
        return (await db.Query<(Guid Acl, Guid? LibraryId)>("""
            select s.id, coalesce(f.library_id, d.library_id)
            from (select distinct securable_id as id from iam.role_assignments
                  where securable_id = any(@aclIds) and row_filter is not null and jsonb_typeof(row_filter) <> 'null') s
            left join docs.folders f on f.securable_id = s.id
            left join docs.documents d on d.securable_id = s.id
            """, new { aclIds }, ct)).GroupBy(x => x.Acl).ToDictionary(g => g.Key, g => g.First().LibraryId);
    }

    /// <summary>
    /// Fields of a document as list filters, sorts and row filters see them, in a query over the read scope (its
    /// <see cref="ReadScope.Joins"/> give <c>vis.vid</c>, the version the person reads): status, file type, size and last
    /// change are those of that version (<see cref="VersionFields"/>, what lists show), every other field is the
    /// document's (<see cref="Field"/>). In memory: <see cref="FieldValue(DocumentRow, VersionFields, string)"/>.
    /// </summary>
    public static (string Sql, FieldKind Kind)? ReadField(string name, LibrarySettings s) => name switch
    {
        "status" => (OfVersionRead("d.status", "status"), FieldKind.Text),
        "contentType" => (OfVersionRead("d.content_type", "content_type"), FieldKind.Text),
        "size" => (OfVersionRead("d.size", "size"), FieldKind.Number),
        "updatedAt" => (OfVersionRead("d.updated_at", "created_at"), FieldKind.Date),
        "updatedBy" => (OfVersionRead("d.updated_by", "created_by"), FieldKind.Uuid),
        _ => Field(name, s),
    };

    /// <summary>A column of the version the person reads: the document's own (they describe its current version) when
    /// that is the one, else the version's; null when they read none.</summary>
    private static string OfVersionRead(string own, string versionColumn) =>
        $"(case when vis.vid = d.current_version_id then {own} else (select rv.{versionColumn} from docs.document_versions rv where rv.id = vis.vid) end)";

    /// <summary>Fields of a document row (built-in names and the library's columns): status, file type, size and last
    /// change are its current version's, a draft's while one waits — queries over the read scope use
    /// <see cref="ReadField"/>.</summary>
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

    /// <summary>A document's field as the in-memory condition evaluator sees it for a person who reads its current
    /// version (same values as <see cref="Field"/>).</summary>
    public static JsonNode? FieldValue(DocumentRow d, string name) => FieldValue(d, VersionFields.Current(d), name);

    /// <summary>A document's field as the in-memory condition evaluator sees it for a person who reads the version of
    /// <paramref name="read"/> (same values as <see cref="ReadField"/>).</summary>
    public static JsonNode? FieldValue(DocumentRow d, VersionFields read, string name) => name switch
    {
        "name" => d.Name,
        "title" => d.Title,
        "createdBy" => d.CreatedBy?.ToString(),
        "createdAt" => d.CreatedAt.ToString("O"),
        "updatedBy" => read.UpdatedBy?.ToString(),
        "updatedAt" => read.UpdatedAt?.ToString("O"),
        "tags" => new JsonArray(d.Tags.Select(t => (JsonNode?)t).ToArray()),
        "status" => read.Status,
        "contentType" => read.ContentType,
        "extension" => d.Extension,
        "size" => read.Size,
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
    /// Rights a person uses on the version they read — reading it, taking its file, opening its history: their row filters
    /// read that version (<see cref="VersionRead"/>), as the read scope's do in lists, counts and search. Every other right
    /// acts on the document itself and its current version, a newer draft or pending version included — adding a version,
    /// editing, moving, deleting, approving the pending version, deleting versions: its row filters read the document's own
    /// columns, so a right limited to a person's own or to old documents never reaches a colleague's draft saved today.
    /// </summary>
    public static bool OnVersionRead(Perm perm) => perm is Perm.ViewItems or Perm.ExportData or Perm.ViewVersions;

    /// <summary>
    /// Does the person hold <paramref name="perm"/> (one bit) on the document? The ACL that decides (the library's, or
    /// the unique permissions of the document or its folder) is read with the item-level row filters of the granting
    /// assignments, as in the read scope — over the version the person reads for the rights used on it
    /// (<see cref="OnVersionRead"/>), over the document itself for the rights that change it.
    /// </summary>
    public Task<bool> Allows(UserContext who, DocumentRow d, LibraryRow lib, Perm perm, CancellationToken ct = default) =>
        Allows(who, d, lib, perm, () => VersionRead(who, d, lib, ct), ct);

    /// <param name="read">the fields of the version the person reads (<see cref="VersionRead"/>), asked for only when a
    /// row filter of a right used on that version decides</param>
    public async Task<bool> Allows(UserContext who, DocumentRow d, LibraryRow lib, Perm perm, Func<Task<VersionFields>> read, CancellationToken ct = default)
    {
        var rows = await access.Rows(who, EffectiveSecurable(d, lib), perm, ct);
        if (!rows.Allowed) return false;
        if (rows.All) return true;
        var ctx = (rows.Principals ?? await access.Principals(who.Id, ct)).Context(who.Ip);
        var fields = OnVersionRead(perm) ? await read() : VersionFields.Current(d);
        return rows.Filters.Any(f => ConditionEvaluator.Evaluate(f, n => FieldValue(d, fields, n), ctx));
    }

    /// <summary>The status, file type, size and last change of the version of the document the person reads
    /// (<c>vis.vid</c> of their read scope, whether or not they may read it): what the row filters of read rights see in
    /// lists, so decisions on reading the document see it too.</summary>
    public async Task<VersionFields> VersionRead(UserContext who, DocumentRow d, LibraryRow lib, CancellationToken ct = default)
    {
        // with nothing newer than the published version everyone reads the current one
        if (d.PublishedVersionId == d.CurrentVersionId) return VersionFields.Current(d);
        var scope = await Scope(who, [lib], ct: ct);
        var r = await db.One<(Guid? Vid, string? Status, long? Size, string? ContentType, DateTime? CreatedAt, Guid? CreatedBy)>($"""
            select vis.vid, rv.status, rv.size, rv.content_type, rv.created_at, rv.created_by
            from docs.documents d {scope.Joins} left join docs.document_versions rv on rv.id = vis.vid
            where d.id = @id
            """, scope.Args(new { id = d.Id }), ct);
        return VersionReadOf(d, new ReadVersion(r.Vid, r.Status, r.Size, r.ContentType, r.CreatedAt, r.CreatedBy));
    }

    /// <summary>A version a person reads (<c>vis.vid</c> of their read scope, with its columns); no id when they read none.</summary>
    public sealed record ReadVersion(Guid? Id, string? Status, long? Size, string? ContentType, DateTime? CreatedAt, Guid? CreatedBy);

    /// <summary><see cref="VersionRead"/> from the version a list already read for its row (<c>vis.vid</c>).</summary>
    public static VersionFields VersionReadOf(DocumentRow d, ReadVersion? read) =>
        d.PublishedVersionId == d.CurrentVersionId ? VersionFields.Current(d)
        : read?.Id is not { } vid ? VersionFields.None
        : vid == d.CurrentVersionId ? VersionFields.Current(d)
        : new VersionFields(read.Status, read.Size, read.ContentType, read.CreatedAt, read.CreatedBy);

    public async Task Demand(UserContext who, DocumentRow d, LibraryRow lib, Perm perm, CancellationToken ct = default, string? message = null)
    {
        who.Require();
        if (!await Allows(who, d, lib, perm, ct)) throw AccessService.Refusal(EffectiveSecurable(d, lib), message);
    }

    /// <summary>The rights the server decides per document with the row filters of the granting assignments
    /// (<see cref="Demand"/>, <see cref="Allows(UserContext, DocumentRow, LibraryRow, Perm, CancellationToken)"/>).</summary>
    public static bool ItemRight(Perm perm) =>
        perm is Perm.ViewItems or Perm.EditItems or Perm.DeleteItems or Perm.ApproveItems or Perm.ExportData or Perm.ViewVersions or Perm.DeleteVersions;

    /// <summary>The rights that change a library's content or settings: while its workspace is archived none of them is
    /// offered (<see cref="LibraryService.RequireWritable"/> refuses them all); permissions and sharing stay, so who may
    /// read what is archived can still be changed.</summary>
    public static readonly IReadOnlySet<string> WriteCodes = new HashSet<string>(StringComparer.Ordinal)
        { "add", "edit", "delete", "delete_versions", "approve", "comment", "manage_lists", "manage_workspace" };

    /// <summary>The codes a page offers: all of <paramref name="codes"/>, or only those that change nothing while the
    /// library's workspace is <paramref name="archived"/>.</summary>
    public static List<string> Offered(IEnumerable<string> codes, bool archived) =>
        archived ? codes.Where(c => !WriteCodes.Contains(c)).ToList() : codes.ToList();

    /// <summary>
    /// Permission codes on a document for the UI, each decided as the server decides the actions it offers: the item
    /// rights (<see cref="ItemRight"/>) with their row filters, as <see cref="Demand"/> does; «طراحی فرم و فهرست» is the
    /// library's (what «لغو قفل» checks, <c>DocumentService.DiscardCheckOut</c>); the others are the rights on the ACL that
    /// decides for the document.
    /// </summary>
    public Task<List<string>> Codes(UserContext who, DocumentRow d, LibraryRow lib, CancellationToken ct = default) =>
        Codes(who, d, lib, () => VersionRead(who, d, lib, ct), ct);

    /// <param name="read">the fields of the version the person reads, asked for only when a row filter of a right used on
    /// it decides (a list row passes those of the version it shows, <see cref="VersionReadOf"/>)</param>
    public async Task<List<string>> Codes(UserContext who, DocumentRow d, LibraryRow lib, Func<Task<VersionFields>> read, CancellationToken ct = default)
    {
        var eff = EffectiveSecurable(d, lib);
        var perms = await access.Effective(who, eff, ct);
        var libraryPerms = eff == lib.SecurableId ? perms : await access.Effective(who, lib.SecurableId, ct);
        var codes = new List<string>();
        Task<VersionFields>? fields = null;
        foreach (var info in Perms.Catalog)
        {
            if (((long)info.Perm & Perms.GlobalMask) != 0) continue;
            if (!(info.Perm == Perm.ManageLists ? libraryPerms : perms).Has(info.Perm)) continue;
            if (ItemRight(info.Perm) && !await Allows(who, d, lib, info.Perm, () => fields ??= read(), ct)) continue;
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
    public async Task<Guid?> VisibleVersion(UserContext who, Guid documentId, LibraryRow lib, bool includeDeleted = false, CancellationToken ct = default) =>
        (await Visibility(who, documentId, lib, includeDeleted, ct))?.Version;

    /// <summary>The version the person sees, and whether they see drafts (<see cref="ReadScope.DraftSql"/>: the current
    /// draft or pending version and, in the history, drafts and rejected versions). A reader's version is the current
    /// one as soon as it is published, so "sees the current version" does not tell readers from editors.</summary>
    public async Task<(Guid Version, bool Drafts)?> Visibility(UserContext who, Guid documentId, LibraryRow lib, bool includeDeleted = false, CancellationToken ct = default)
    {
        var scope = await Scope(who, [lib], ct: ct);
        var where = includeDeleted ? $"(l.deleted_at is null and vis.vid is not null and {scope.AccessSql})" : scope.Where;
        var row = await db.One<(Guid? Version, bool Drafts)>($"select vis.vid, {scope.DraftSql} from docs.documents d {scope.Joins} where d.id = @documentId and {where}",
            scope.Args(new { documentId }), ct);
        return row.Version is { } v ? (v, row.Drafts) : null;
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
