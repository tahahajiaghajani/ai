using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Documents;

public sealed record UploadOptions(string? Comment = null, bool? Publish = null, bool Replace = false, JsonObject? Metadata = null,
    List<string>? Tags = null, string? Title = null);

public sealed record UploadItem(string Name, string Outcome, Guid? DocumentId = null, string? Version = null, string? Status = null, string? Error = null);

public sealed record DocumentUpdate(string? Name, string? Title, JsonObject? Metadata, List<string>? Tags);
/// <summary>The same change to many documents: the columns given (an empty value clears one; the others keep theirs) and tags added or removed.</summary>
public sealed record BulkUpdate(List<Guid>? Ids, JsonObject? Metadata, List<string>? AddTags = null, List<string>? RemoveTags = null);
/// <summary>One document of a bulk change: saved, or refused with the status and reason a change of it alone would get.</summary>
public sealed record BulkResult(Guid Id, bool Ok, int? Status = null, string? Error = null);
public sealed record MoveRequest(Guid? FolderId);
/// <summary>Submit / approve / reject: a comment and the version the person reviewed (the current one when they acted).</summary>
public sealed record CommentRequest(string? Comment, Guid? VersionId = null);
public sealed record ListQuery(Guid? FolderId, bool Recursive = false, string? Q = null, string? Tags = null, string? Status = null, string? Filter = null,
    string? Sort = null, bool Desc = false, int Page = 1, int PageSize = 50);

/// <summary>Documents of a library: upload (new or a new version), versions major/minor with restore, check-out and
/// check-in, content approval (draft → pending → published), metadata and tags, move/rename, recycle, unique
/// permissions on demand, and permission-trimmed lists. Every new version is queued for indexing.</summary>
public sealed class DocumentService(Db db, AccessService access, Securables securables, DocAccess docAccess, LibraryService libraries,
    AuditService audit, JobQueue queue, Notifier notifier, SettingsService settings, BlobStore blobs)
{
    public const string IngestKind = "docs.ingest";

    public async Task<(DocumentRow Doc, LibraryRow Lib)> Load(Guid id, bool includeDeleted = false, CancellationToken ct = default)
    {
        var d = await db.One<DocumentRow>("select * from docs.documents where id = @id", new { id }, ct);
        if (d is null || (!includeDeleted && d.DeletedAt is not null)) throw ApiException.NotFound("سند پیدا نشد.");
        var lib = await db.One<LibraryRow>("select * from docs.libraries where id = @id and deleted_at is null", new { id = d.LibraryId }, ct)
                  ?? throw ApiException.NotFound("سند پیدا نشد.");
        return (d, lib);
    }

    /// <summary>Loads a document the person can see (404 otherwise, so existence is not revealed) and the version they see.</summary>
    public async Task<(DocumentRow Doc, LibraryRow Lib, Guid Visible)> LoadVisible(UserContext who, Guid id, CancellationToken ct = default)
    {
        var (d, lib, v, _) = await LoadView(who, id, ct);
        return (d, lib, v);
    }

    /// <summary><see cref="LoadVisible"/> and whether the person sees drafts (<see cref="DocAccess.Visibility"/>).</summary>
    public async Task<(DocumentRow Doc, LibraryRow Lib, Guid Visible, bool Drafts)> LoadView(UserContext who, Guid id, CancellationToken ct = default)
    {
        var (d, lib) = await Load(id, ct: ct);
        var v = await docAccess.Visibility(who, id, lib, ct: ct) ?? throw ApiException.NotFound("سند پیدا نشد.");
        return (d, lib, v.Version, v.Drafts);
    }

    // ------------------------------------------------------------------------------------------ upload

    /// <summary>Checked before an upload body is read, so nobody fills the store with files they may not save here.</summary>
    public async Task PrecheckUpload(UserContext who, Guid libraryId, Guid? folderId, bool replace, CancellationToken ct = default)
    {
        who.Require();
        var lib = await libraries.Library(libraryId, ct);
        if (folderId is { } f) await libraries.Folder(f, libraryId, ct);
        var sec = await docAccess.FolderSecurable(folderId, lib, ct);
        var p = await access.Effective(who, sec, ct);
        if (!p.Has(Perm.AddItems) && !(replace && p.Has(Perm.EditItems))) throw ApiException.Forbidden("برای بارگذاری در اینجا دسترسی «افزودن» لازم است.");
        await libraries.RequireWritableNow(lib, ct);
    }

    /// <summary>Checked before a new version's file is read: the document is visible and editable.</summary>
    public async Task PrecheckVersion(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای نسخهٔ جدید دسترسی «ویرایش» لازم است.");
        await libraries.RequireWritableNow(lib, ct);
    }

    public async Task<List<UploadItem>> Upload(UserContext who, Guid libraryId, Guid? folderId, IReadOnlyList<(BlobInfo Blob, string? RelativeDir)> files,
        UploadOptions options, CancellationToken ct = default)
    {
        var lib = await libraries.Library(libraryId, ct);
        if (folderId is { } f) await libraries.Folder(f, libraryId, ct);
        var results = new List<UploadItem>();
        var folders = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        QueueFullException? full = null;
        foreach (var (blob, dir) in files)
        {
            // past the person's backlog cap (Core/Jobs/Backlog.cs) the rest of the batch is not taken either
            if (full is not null)
            {
                results.Add(new UploadItem(blob.FileName, "error", Error: full.Message));
                continue;
            }
            try
            {
                var target = string.IsNullOrEmpty(dir) ? folderId : await EnsurePath(who, lib, folderId, dir, folders, ct);
                results.Add(await CreateOrVersion(who, lib, target, blob, options, ct));
            }
            catch (QueueFullException e)
            {
                full = e;
                results.Add(new UploadItem(blob.FileName, "error", Error: e.Message));
            }
            catch (ApiException e)
            {
                results.Add(new UploadItem(blob.FileName, "error", Error: Describe(e)));
            }
        }
        // nothing of it was taken for a full queue: the request itself is refused (429 with Retry-After)
        if (full is not null && results.All(r => r.Outcome == "error")) throw full;
        return results;
    }

    /// <summary>Folders of a relative path (zip entries «الف/ب/c.pdf»), created when missing.</summary>
    private async Task<Guid?> EnsurePath(UserContext who, LibraryRow lib, Guid? baseFolder, string dir, Dictionary<string, Guid?> cache, CancellationToken ct)
    {
        if (cache.TryGetValue(dir, out var known)) return known;
        var current = baseFolder;
        var walked = "";
        foreach (var seg in dir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            walked += "/" + seg;
            if (cache.TryGetValue(walked, out var hit)) { current = hit; continue; }
            var name = LibraryService.CleanName(seg, "نام پوشه");
            var existing = await db.Scalar<Guid?>("""
                select id from docs.folders where library_id = @lib and parent_id is not distinct from @parent and lower(name) = lower(@name) and deleted_at is null
                """, new { lib = lib.Id, parent = current, name }, ct);
            if (existing is null)
            {
                var id = await libraries.CreateFolder(who, lib.Id, new FolderInput(current, name), ct);
                existing = id;
            }
            current = existing;
            cache[walked] = current;
        }
        cache[dir] = current;
        return current;
    }

    public async Task<UploadItem> CreateOrVersion(UserContext who, LibraryRow lib, Guid? folderId, BlobInfo blob, UploadOptions o, CancellationToken ct = default)
    {
        var name = LibraryService.CleanName(blob.FileName, "نام فایل");
        var ext = Path.GetExtension(name).ToLowerInvariant();
        if (lib.Parsed.AllowedExtensions.Count > 0 && !lib.Parsed.AllowedExtensions.Contains(ext))
            throw ApiException.BadRequest($"بارگذاری فایل «{ext}» در این کتابخانه مجاز نیست.", "type_not_allowed");
        // whether a name is taken in a folder is told only to people who may add there (or replace a document they
        // see): otherwise a zip upload would probe the names inside folders the person cannot open
        var mayAdd = await access.Has(who, await docAccess.FolderSecurable(folderId, lib, ct), Perm.AddItems, ct);
        var existing = await db.One<DocumentRow>("""
            select * from docs.documents where library_id = @lib and folder_id is not distinct from @folderId and lower(name) = lower(@name) and deleted_at is null
            """, new { lib = lib.Id, folderId, name }, ct);
        var visible = existing is not null && await docAccess.VisibleVersion(who, existing.Id, lib, ct: ct) is not null;
        if (!mayAdd && !(o.Replace && visible)) throw ApiException.Forbidden("برای بارگذاری در اینجا دسترسی «افزودن» لازم است.");
        if (existing is not null)
        {
            if (!o.Replace) throw ApiException.Conflict($"سندی با نام «{name}» در این پوشه هست؛ برای نسخهٔ جدید «جایگزینی» را بزنید.", "exists");
            if (!visible) throw ApiException.Conflict($"نام «{name}» در این پوشه استفاده شده است.", "exists");
            var v = await AddVersion(who, existing.Id, blob, o.Comment, o.Publish, null, false, ct);
            return new UploadItem(name, "versioned", existing.Id, v.Label, v.Status);
        }
        var s = lib.Parsed;
        var major = !s.Minor || o.Publish == true;
        var (M, m) = major ? (1, 0) : (0, 1);
        var status = StatusFor(s, major);
        // the columns' defaults fill what the upload left empty; a version readers could see (published, or sent for
        // approval) needs every required column, a draft may lack them until it is published
        var metadata = ValidateMetadata(s, WithDefaults(s, o.Metadata), requireAll: status != DocStatus.Draft);
        var tags = CleanTags(o.Tags);
        var id = Guid.CreateVersion7();
        var vid = Guid.CreateVersion7();
        try
        {
            await db.Tx(async (c, tx) =>
            {
                await LibraryService.RequireWritable(tx, lib, ct);
                if (folderId is { } target) await LibraryService.LockLiveFolder(tx, target, ct);
                await c.ExecuteAsync(tx.Cmd("""
                    insert into docs.documents (id, library_id, folder_id, name, title, extension, current_version_id, published_version_id, version_label, status,
                      metadata, tags, scope_securable_id, content_type, size, index_status, created_by, updated_by)
                    values (@id, @lib, @folderId, @name, @title, @ext, @vid, @pub, @label, @status, @metadata, @tags, docs.folder_scope(@folderId),
                      @contentType, @size, 'pending', @by, @by)
                    """, new
                {
                    id, lib = lib.Id, folderId, name, title = string.IsNullOrWhiteSpace(o.Title) ? null : o.Title.Trim(), ext, vid,
                    pub = status == DocStatus.Published ? vid : (Guid?)null, label = Label(M, m), status, metadata = new Jsonb(metadata), tags,
                    contentType = blob.ContentType, size = blob.Size, by = who.User?.Id,
                }, ct));
                await InsertVersion(tx, vid, id, M, m, blob, o.Comment, status, who, null, ct);
                await Enqueue(tx, vid, who, false, ct);
                await audit.Write(who, "documents.uploaded", "document", id.ToString(),
                    new { library = lib.Id, folder = folderId, name, version = Label(M, m), status, blob = blob.Id, blob.Sha256, blob.Size }, lib.WorkspaceId, tx, ct);
            }, ct);
        }
        catch (PostgresException e) when (e.SqlState == "23505")
        {
            throw ApiException.Conflict($"سندی با نام «{name}» در این پوشه هست.", "exists");
        }
        return new UploadItem(name, "created", id, Label(M, m), status);
    }

    public static string Label(int major, int minor) => $"{major}.{minor}";

    /// <summary>Status of a new version: a major version is published (or waits for approval); a minor one is a draft.</summary>
    public static string StatusFor(LibrarySettings s, bool major) => !major ? DocStatus.Draft : s.ContentApproval ? DocStatus.Pending : DocStatus.Published;

    private static Task InsertVersion(NpgsqlTransaction tx, Guid vid, Guid docId, int major, int minor, BlobInfo blob, string? comment, string status,
        UserContext who, Guid? restoredFrom, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("""
            insert into docs.document_versions (id, document_id, major, minor, label, blob_id, size, comment, file_name, content_type, status, restored_from, created_by)
            values (@vid, @docId, @major, @minor, @label, @blob, @size, @comment, @fileName, @contentType, @status, @restoredFrom, @by)
            """, new
        {
            vid, docId, major, minor, label = Label(major, minor), blob = blob.Id, size = blob.Size, comment = Trim(comment, 1000),
            fileName = blob.FileName, contentType = blob.ContentType, status, restoredFrom, by = who.User?.Id,
        }, ct));

    private Task Enqueue(NpgsqlTransaction tx, Guid versionId, UserContext who, bool bulk, CancellationToken ct) =>
        queue.Enqueue(Lanes.Ingest, IngestKind, new { versionId, bulk }, new EnqueueOptions(bulk ? -10 : 0, OwnerId: who.User?.Id, DedupeKey: "docs.ingest:" + versionId, Admit: true), tx, ct);

    private static string? Trim(string? s, int max) => string.IsNullOrWhiteSpace(s) ? null : s.Trim().Length > max ? s.Trim()[..max] : s.Trim();

    // ------------------------------------------------------------------------------------------ versions

    /// <summary>A new version of a document (upload, check-in, restore). Major or minor per the library's versioning;
    /// checked-out documents accept versions only from the person who checked them out.</summary>
    public async Task<VersionRow> AddVersion(UserContext who, Guid documentId, BlobInfo blob, string? comment, bool? major, Guid? restoredFrom,
        bool releaseCheckout, CancellationToken ct = default)
    {
        var (doc, lib) = await Load(documentId, ct: ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای نسخهٔ جدید دسترسی «ویرایش» لازم است.");
        if (lib.Parsed.AllowedExtensions.Count > 0 && !lib.Parsed.AllowedExtensions.Contains(Path.GetExtension(blob.FileName).ToLowerInvariant()))
            throw ApiException.BadRequest($"بارگذاری فایل «{Path.GetExtension(blob.FileName)}» در این کتابخانه مجاز نیست.", "type_not_allowed");
        var s = lib.Parsed;
        VersionRow? created = null;
        var pruned = new List<(Guid Id, Guid Blob)>();
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            await CheckOutRule(c, tx, d, s, who, ct);
            var cur = await c.QueryFirstAsync<VersionRow>(tx.Cmd("select * from docs.document_versions where id = @id", new { id = d.CurrentVersionId }, ct));
            var isMajor = !s.Minor || major == true;
            var (M, m) = isMajor ? (cur.Major + 1, 0) : (cur.Major, cur.Minor + 1);
            var status = StatusFor(s, isMajor);
            if (status != DocStatus.Draft) RequireComplete(s, d.Metadata);
            var vid = Guid.CreateVersion7();
            await InsertVersion(tx, vid, documentId, M, m, blob, comment, status, who, restoredFrom, ct);
            var published = status == DocStatus.Published ? vid : d.PublishedVersionId;
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set current_version_id = @vid, published_version_id = @published, version_label = @label, status = @status,
                  content_type = @contentType, size = @size, index_status = 'pending', index_error = null, updated_by = @by, updated_at = now(),
                  checked_out_by = case when @release then null else checked_out_by end, checked_out_at = case when @release then null else checked_out_at end
                where id = @documentId
                """, new { vid, published, label = Label(M, m), status, contentType = blob.ContentType, size = blob.Size, by = who.User?.Id, documentId, release = releaseCheckout }, ct));
            pruned = await Prune(tx, documentId, s, vid, published, ct);
            await Enqueue(tx, vid, who, false, ct);
            await audit.Write(who, restoredFrom is null ? "documents.version_added" : "documents.version_restored", "document", documentId.ToString(),
                new { version = Label(M, m), status, comment, restoredFrom, blob = blob.Id, blob.Sha256, pruned = pruned.Select(p => p.Id) }, lib.WorkspaceId, tx, ct);
            created = await c.QueryFirstAsync<VersionRow>(tx.Cmd("select * from docs.document_versions where id = @vid", new { vid }, ct));
        }, ct);
        // the files of the versions the library's limit removed, unless something else still uses them
        if (pruned.Count > 0) await blobs.Collect(pruned.Select(p => p.Blob), ct);
        return created!;
    }

    private static async Task CheckOutRule(NpgsqlConnection c, NpgsqlTransaction tx, DocumentRow d, LibrarySettings s, UserContext who, CancellationToken ct)
    {
        var me = who.User?.Id;
        if (d.CheckedOutBy is { } by && by != me)
        {
            var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("select display_name from iam.users where id = @by", new { by }, ct));
            throw ApiException.Conflict($"این سند در اختیار «{name ?? "کاربر دیگر"}» است (قفل برای ویرایش).", "checked_out");
        }
        if (s.RequireCheckout && d.CheckedOutBy is null && !who.IsSystem)
            throw ApiException.Conflict("در این کتابخانه ابتدا باید سند را برای ویرایش قفل کنید.", "checkout_required");
    }

    /// <summary>Keeps the library's version limit (never the current or published version); with versioning off only
    /// those two stay. Chunks of removed versions go too; returns the removed versions and their files.</summary>
    private static async Task<List<(Guid Id, Guid Blob)>> Prune(NpgsqlTransaction tx, Guid documentId, LibrarySettings s, Guid current, Guid? published, CancellationToken ct)
    {
        var c = tx.Connection!;
        List<Guid> remove;
        if (s.Versioning == "none")
            remove = (await c.QueryAsync<Guid>(tx.Cmd("select id from docs.document_versions where document_id = @documentId and id <> @current and id is distinct from @published",
                new { documentId, current, published }, ct))).ToList();
        else if (s.MaxVersions > 0)
            remove = (await c.QueryAsync<Guid>(tx.Cmd("""
                select id from (
                  select id, dense_rank() over (order by major desc) as rk from docs.document_versions where document_id = @documentId) v
                where rk > @max and id <> @current and id is distinct from @published
                """, new { documentId, max = s.MaxVersions, current, published }, ct))).ToList();
        else return [];
        if (remove.Count == 0) return [];
        await c.ExecuteAsync(tx.Cmd("delete from docs.chunks where version_id = any(@remove)", new { remove = remove.ToArray() }, ct));
        return (await c.QueryAsync<(Guid, Guid)>(tx.Cmd("delete from docs.document_versions where id = any(@remove) returning id, blob_id",
            new { remove = remove.ToArray() }, ct))).ToList();
    }

    public async Task<List<JsonObject>> Versions(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _, drafts) = await LoadView(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.ViewVersions, ct, "دسترسی «مشاهدهٔ نسخه‌ها» را ندارید.");
        return await db.Rows("""
            select v.id, v.major, v.minor, v.label, v.size, v.comment, v.file_name, v.content_type, v.status, v.approved_at, v.approval_comment,
                   v.index_status, v.index_error, v.pages, v.created_at, v.created_by, u.display_name as created_by_name, a.display_name as approved_by_name,
                   (v.id = d.current_version_id) as is_current, (v.id = d.published_version_id) as is_published, r.label as restored_from_label
            from docs.document_versions v join docs.documents d on d.id = v.document_id
            left join iam.users u on u.id = v.created_by left join iam.users a on a.id = v.approved_by
            left join docs.document_versions r on r.id = v.restored_from
            where v.document_id = @documentId and (@drafts or v.status = 'published')
            order by v.major desc, v.minor desc
            """, new { documentId, drafts }, ct);
    }

    /// <summary>A version a person may open: the one they see, or (with «مشاهدهٔ نسخه‌ها») an older one; readers who do
    /// not see drafts only get published versions.</summary>
    public async Task<(DocumentRow Doc, LibraryRow Lib, VersionRow Version)> OpenVersion(UserContext who, Guid documentId, Guid? versionId, CancellationToken ct = default)
    {
        var (doc, lib, visible, drafts) = await LoadView(who, documentId, ct);
        var vid = versionId ?? visible;
        var v = await db.One<VersionRow>("select * from docs.document_versions where id = @vid and document_id = @documentId", new { vid, documentId }, ct)
                ?? throw ApiException.NotFound("نسخه پیدا نشد.");
        if (vid != visible)
        {
            if (!drafts && v.Status != DocStatus.Published) throw ApiException.NotFound("نسخه پیدا نشد.");
            await docAccess.Demand(who, doc, lib, Perm.ViewVersions, ct, "دسترسی «مشاهدهٔ نسخه‌ها» را ندارید.");
        }
        return (doc, lib, v);
    }

    public async Task<VersionRow> RestoreVersion(UserContext who, Guid documentId, Guid versionId, CancellationToken ct = default)
    {
        var (_, _, v) = await OpenVersion(who, documentId, versionId, ct);
        var blob = await db.One<BlobInfo>("select * from core.blobs where id = @id", new { id = v.BlobId }, ct) ?? throw ApiException.NotFound("فایل نسخه پیدا نشد.");
        return await AddVersion(who, documentId, blob, $"بازگردانی نسخهٔ {DocText.Fa(v.Label)}", null, v.Id, false, ct);
    }

    /// <summary>Deletes an old version: one the person may open (<see cref="OpenVersion"/>: their version history shows
    /// it, drafts and rejected versions only to those who see drafts), never the current or the published one.</summary>
    public async Task DeleteVersion(UserContext who, Guid documentId, Guid versionId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await OpenVersion(who, documentId, versionId, ct);
        await docAccess.Demand(who, doc, lib, Perm.DeleteVersions, ct, "دسترسی «حذف نسخه‌ها» را ندارید.");
        if (versionId == doc.CurrentVersionId || versionId == doc.PublishedVersionId) throw ApiException.BadRequest("نسخهٔ جاری یا منتشرشده را نمی‌توان حذف کرد.");
        var file = await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var (label, blob) = await c.QueryFirstOrDefaultAsync<(string?, Guid)>(tx.Cmd("""
                delete from docs.document_versions where id = @versionId and document_id = @documentId returning label, blob_id
                """, new { versionId, documentId }, ct));
            if (label is null) throw ApiException.NotFound("نسخه پیدا نشد.");
            await c.ExecuteAsync(tx.Cmd("delete from docs.chunks where version_id = @versionId", new { versionId }, ct));
            await audit.Write(who, "documents.version_deleted", "document", documentId.ToString(), new { version = label }, lib.WorkspaceId, tx, ct);
            return blob;
        }, ct);
        // its file, unless another version (a restore) or anything else still uses it
        await blobs.Collect([file], ct);
    }

    // ------------------------------------------------------------------------------------------ check-out / check-in

    public async Task CheckOut(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای قفل کردن سند دسترسی «ویرایش» لازم است.");
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            if (d.CheckedOutBy == who.User?.Id) return;
            if (d.CheckedOutBy is not null) await CheckOutRule(c, tx, d, lib.Parsed, who, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.documents set checked_out_by = @me, checked_out_at = now() where id = @documentId", new { me = who.User?.Id, documentId }, ct));
            await audit.Write(who, "documents.checked_out", "document", documentId.ToString(), new { d.Name }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>Check-in: with a file a new version is saved and the lock released in one step; without one the lock is released.</summary>
    public async Task<VersionRow?> CheckIn(UserContext who, Guid documentId, BlobInfo? blob, string? comment, bool? major, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        if (doc.CheckedOutBy != who.User?.Id) throw ApiException.Conflict("این سند در اختیار شما نیست.", "not_checked_out");
        if (blob is not null) return await AddVersion(who, documentId, blob, comment, major, null, releaseCheckout: true, ct);
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.documents set checked_out_by = null, checked_out_at = null where id = @documentId and checked_out_by = @me",
                new { documentId, me = who.User?.Id }, ct));
            await audit.Write(who, "documents.checked_in", "document", documentId.ToString(), new { doc.Name, comment }, lib.WorkspaceId, tx, ct);
        }, ct);
        return null;
    }

    /// <summary>Releases a lock without a new version: the holder, or someone who may approve or manage the library («لغو قفل»).</summary>
    public async Task DiscardCheckOut(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        if (doc.CheckedOutBy is null) return;
        if (doc.CheckedOutBy != who.User?.Id && !await docAccess.Allows(who, doc, lib, Perm.ApproveItems, ct) && !await access.Has(who, lib.SecurableId, Perm.ManageLists, ct))
            throw ApiException.Forbidden("فقط کسی که سند را قفل کرده یا مدیر کتابخانه می‌تواند قفل را لغو کند.");
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.documents set checked_out_by = null, checked_out_at = null where id = @documentId", new { documentId }, ct));
            await audit.Write(who, "documents.checkout_discarded", "document", documentId.ToString(), new { doc.Name, holder = doc.CheckedOutBy }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ content approval

    /// <summary>Publish the current draft: a minor version becomes the next major; with content approval it waits for
    /// an approver, otherwise readers see it at once. <paramref name="versionId"/> is the version the person looked at:
    /// a newer one saved meanwhile is not published in its place.</summary>
    public async Task Submit(UserContext who, Guid documentId, Guid? versionId, string? comment, CancellationToken ct = default)
    {
        var (doc, lib, visible) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct);
        var reviewed = ReviewedVersion(versionId);
        ReadsCurrent(doc, visible, reviewed, "نسخه‌ای را که منتشر می‌شود نمی‌توانید ببینید؛ فقط نسخه‌ای را می‌توان منتشر کرد که آن را می‌بینید.");
        var s = lib.Parsed;
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            SameVersion(d, reviewed);
            if (d.CheckedOutBy is { } holder && holder != who.User?.Id) await CheckOutRule(c, tx, d, s, who, ct);
            if (d.Status is DocStatus.Published or DocStatus.Pending) throw ApiException.BadRequest(d.Status == DocStatus.Pending ? "سند در انتظار تأیید است." : "سند منتشر شده است.");
            RequireComplete(s, d.Metadata);
            var cur = await c.QueryFirstAsync<VersionRow>(tx.Cmd("select * from docs.document_versions where id = @id", new { id = d.CurrentVersionId }, ct));
            var (M, m) = cur.Minor == 0 ? (cur.Major, 0) : (cur.Major + 1, 0);
            var status = s.ContentApproval ? DocStatus.Pending : DocStatus.Published;
            await c.ExecuteAsync(tx.Cmd("update docs.document_versions set major = @M, minor = 0, label = @label, status = @status, comment = coalesce(@comment, comment) where id = @id",
                new { M, label = Label(M, m), status, comment = Trim(comment, 1000), id = cur.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set status = @status, version_label = @label, updated_at = now(),
                  published_version_id = case when @status = 'published' then current_version_id else published_version_id end
                where id = @documentId
                """, new { status, label = Label(M, m), documentId }, ct));
            await audit.Write(who, status == DocStatus.Pending ? "documents.submitted" : "documents.published", "document", documentId.ToString(),
                new { from = cur.Label, version = Label(M, m), comment }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>Approves (publishes) or rejects the pending version <paramref name="versionId"/>, the one the approver
    /// reviewed and reads (403 for someone who reads only the published version): if another version became current
    /// meanwhile, nothing is decided (409).</summary>
    public async Task Approve(UserContext who, Guid documentId, bool approve, Guid? versionId, string? comment, CancellationToken ct = default)
    {
        var (doc, lib, visible) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.ApproveItems, ct, "دسترسی «تأیید محتوا» را ندارید.");
        var reviewed = ReviewedVersion(versionId);
        ReadsCurrent(doc, visible, reviewed, "نسخهٔ در انتظار تأیید را نمی‌توانید ببینید؛ فقط نسخه‌ای را می‌توان تأیید یا رد کرد که آن را می‌بینید.");
        if (!approve && string.IsNullOrWhiteSpace(comment)) throw ApiException.Validation(new Dictionary<string, string[]> { ["comment"] = ["دلیل رد را بنویسید."] });
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            SameVersion(d, reviewed);
            if (d.Status != DocStatus.Pending) throw ApiException.BadRequest("این سند در انتظار تأیید نیست.");
            var cur = await c.QueryFirstAsync<VersionRow>(tx.Cmd("select * from docs.document_versions where id = @id", new { id = d.CurrentVersionId }, ct));
            if (await MakerChecker(who, d.Status, cur.CreatedBy, ct) is { } fourEyes) throw ApiException.Forbidden(fourEyes);
            if (approve) RequireComplete(lib.Parsed, d.Metadata);
            var status = approve ? DocStatus.Published : DocStatus.Rejected;
            await c.ExecuteAsync(tx.Cmd("""
                update docs.document_versions set status = @status, approved_by = @me, approved_at = now(), approval_comment = @comment where id = @id
                """, new { status, me = who.User?.Id, comment = Trim(comment, 1000), id = cur.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set status = @status, updated_at = now(),
                  published_version_id = case when @status = 'published' then current_version_id else published_version_id end
                where id = @documentId
                """, new { status, documentId }, ct));
            if (cur.CreatedBy is { } author && author != who.User?.Id)
                await notifier.Add(tx, new NotificationInput(author, "documents.approval",
                    approve ? $"سند «{d.Name}» تأیید و منتشر شد" : $"سند «{d.Name}» رد شد",
                    approve ? comment : $"دلیل: {comment}", $"/documents/{documentId}", new { documentId, version = cur.Label }), ct);
            await audit.Write(who, approve ? "documents.approved" : "documents.rejected", "document", documentId.ToString(),
                new { version = cur.Label, comment }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    public const string MakerCheckerMessage = "تأییدکننده نمی‌تواند نویسندهٔ همین نسخه باشد (اصل چهار چشم).";

    /// <summary>
    /// The four-eyes rule (<c>SecuritySettings.MakerChecker</c>): the author of the pending version neither approves nor
    /// rejects it. The message the server refuses them with, or null when the rule lets the person decide — whether they
    /// hold «تأیید محتوا» is the rights codes' business (<see cref="DocAccess.Codes(UserContext, DocumentRow, LibraryRow, CancellationToken)"/>),
    /// which keep it: it also lets them discard someone else's lock. The document page and the list rows carry it as
    /// «makerChecker», so neither offers the decision the server refuses.
    /// </summary>
    /// <param name="pendingAuthor">the author of the document's current version, when that is the version the person reads</param>
    public async Task<string?> MakerChecker(UserContext who, string status, Guid? pendingAuthor, CancellationToken ct = default) =>
        status == DocStatus.Pending && pendingAuthor is { } author && author == who.User?.Id && (await settings.Get<SecuritySettings>(ct)).MakerChecker
            ? MakerCheckerMessage : null;

    private static Guid ReviewedVersion(Guid? versionId) =>
        versionId ?? throw ApiException.Validation(new Dictionary<string, string[]> { ["versionId"] = ["نسخه‌ای را که بررسی کردید مشخص کنید."] });

    /// <summary>
    /// A person decides only on a version they read (docs/spec/ACCESS.md): the current version — the draft or pending one
    /// that would be published — is the one they see (<see cref="LoadVisible"/>; not only the published version while a
    /// newer one waits), and the one they reviewed. Checked again under the lock (<see cref="SameVersion"/>), so the
    /// version decided on is the one they read.
    /// </summary>
    private static void ReadsCurrent(DocumentRow d, Guid visible, Guid reviewed, string message)
    {
        if (visible != d.CurrentVersionId) throw ApiException.Forbidden(message);
        SameVersion(d, reviewed);
    }

    /// <summary>Inside the locked transaction: the version acted on is still the current one.</summary>
    private static void SameVersion(DocumentRow d, Guid reviewed)
    {
        if (d.CurrentVersionId != reviewed)
            throw ApiException.Conflict("پس از باز کردن شما نسخهٔ تازه‌ای از این سند ثبت شده است؛ نسخهٔ تازه را ببینید و دوباره تصمیم بگیرید.", "version_changed");
    }

    // ------------------------------------------------------------------------------------------ metadata, move, delete

    public async Task Update(UserContext who, Guid documentId, DocumentUpdate input, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای ویرایش مشخصات سند دسترسی «ویرایش» لازم است.");
        var tags = input.Tags is null ? null : CleanTags(input.Tags);
        string? name = null;
        if (input.Name is not null)
        {
            name = LibraryService.CleanName(input.Name, "نام سند");
            var ext = Path.GetExtension(doc.Name);
            if (!name.EndsWith(ext, StringComparison.OrdinalIgnoreCase)) name += ext;
        }
        try
        {
            await db.Tx(async (c, tx) =>
            {
                await LibraryService.RequireWritable(tx, lib, ct);
                var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
                await CheckOutRule(c, tx, d, lib.Parsed, who, ct);
                // required columns against the status under the lock: what readers could see keeps them
                var metadata = input.Metadata is null ? null : ValidateMetadata(lib.Parsed, input.Metadata, requireAll: ReadersSee(d));
                await c.ExecuteAsync(tx.Cmd("""
                    update docs.documents set name = coalesce(@name, name), title = case when @setTitle then @title else title end,
                      metadata = coalesce(@metadata, metadata), tags = coalesce(@tags, tags), updated_by = @by, updated_at = now()
                    where id = @documentId
                    """, new
                {
                    name, setTitle = input.Title is not null, title = string.IsNullOrWhiteSpace(input.Title) ? null : input.Title.Trim(),
                    metadata = new Jsonb(metadata), tags, by = who.User?.Id, documentId, // Jsonb(null) is SQL null: the metadata stay
                }, ct));
                if (name is not null && d.SecurableId is { } s) await securables.Rename(tx, s, name, ct);
                await audit.Write(who, "documents.updated", "document", documentId.ToString(),
                    new { name, input.Title, metadata, tags, previous = new { d.Name, d.Title, d.Metadata, d.Tags } }, lib.WorkspaceId, tx, ct);
            }, ct);
        }
        catch (PostgresException e) when (e.SqlState == "23505")
        {
            throw ApiException.Conflict($"سندی با نام «{name}» در این پوشه هست.", "exists");
        }
    }

    /// <summary>Most documents one bulk change takes.</summary>
    public const int BulkLimit = 500;

    /// <summary>
    /// The same change to many documents (the library list's «ویرایش گروهی»). Each document is checked and saved on its
    /// own as <see cref="Update"/> would — visible to the person, «ویرایش» on it (its row filter included), its lock, its
    /// required columns — so one refused is reported with its status and reason while the others are saved. A document
    /// the person cannot see is reported as not found, as opening it would be.
    /// </summary>
    public async Task<List<BulkResult>> BulkUpdate(UserContext who, BulkUpdate input, CancellationToken ct = default)
    {
        who.Require();
        var ids = (input.Ids ?? []).Distinct().ToList();
        if (ids.Count == 0) throw ApiException.BadRequest("سندی انتخاب نشده است.");
        if (ids.Count > BulkLimit) throw ApiException.BadRequest($"در هر بار حداکثر {DocText.Fa(BulkLimit)} سند را می‌توان ویرایش کرد.");
        var add = CleanTags(input.AddTags);
        var remove = CleanTags(input.RemoveTags);
        if (input.Metadata is not { Count: > 0 } && add.Count == 0 && remove.Count == 0) throw ApiException.BadRequest("تغییری مشخص نشده است.");
        var results = new List<BulkResult>(ids.Count);
        foreach (var id in ids)
        {
            try
            {
                await Patch(who, id, input.Metadata, add, remove, ct);
                results.Add(new BulkResult(id, true));
            }
            catch (ApiException e)
            {
                results.Add(new BulkResult(id, false, e.Status, Describe(e)));
            }
        }
        return results;
    }

    /// <summary>One document of <see cref="BulkUpdate"/>: the values merged into its own under its lock.</summary>
    private async Task Patch(UserContext who, Guid documentId, JsonObject? values, List<string> add, List<string> remove, CancellationToken ct)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای ویرایش مشخصات سند دسترسی «ویرایش» لازم است.");
        var s = lib.Parsed;
        await db.Tx(async (c, tx) =>
        {
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            await CheckOutRule(c, tx, d, s, who, ct);
            JsonObject? metadata = null;
            if (values is { Count: > 0 })
            {
                var merged = d.Metadata?.DeepClone().AsObject() ?? new JsonObject();
                foreach (var (key, value) in values)
                    if (s.Columns.Any(col => col.Key == key)) merged[key] = value?.DeepClone();
                metadata = ValidateMetadata(s, merged, requireAll: ReadersSee(d));
            }
            var tags = add.Count == 0 && remove.Count == 0 ? null
                : CleanTags(d.Tags.Concat(add).Where(t => !remove.Contains(t, StringComparer.OrdinalIgnoreCase)));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set metadata = coalesce(@metadata, metadata), tags = coalesce(@tags, tags), updated_by = @by, updated_at = now()
                where id = @documentId
                """, new { metadata = new Jsonb(metadata), tags = tags?.ToArray(), by = who.User?.Id, documentId }, ct));
            await audit.Write(who, "documents.updated", "document", documentId.ToString(),
                new { metadata, tags, bulk = true, previous = new { d.Metadata, d.Tags } }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Move(UserContext who, Guid documentId, Guid? folderId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        if (doc.FolderId == folderId) return;
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای انتقال سند دسترسی «ویرایش» لازم است.");
        if (folderId is { } f) await libraries.Folder(f, lib.Id, ct);
        var target = await docAccess.FolderSecurable(folderId, lib, ct);
        await access.Demand(who, target, Perm.AddItems, ct, "در پوشهٔ مقصد دسترسی «افزودن» ندارید.");
        try
        {
            // a document with permissions of its own goes under the folder's: what it gives is then held there, and while
            // it inherits it reads that folder's ACL (separation of duties: Securables.Reparenting)
            await securables.Reparenting(who, doc.SecurableId is { } own ? [own] : [], [target], "documents.moved", async (c, tx) =>
            {
                await LibraryService.RequireWritable(tx, lib, ct);
                if (folderId is { } into) await LibraryService.LockLiveFolder(tx, into, ct);
                var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
                await CheckOutRule(c, tx, d, lib.Parsed, who, ct);
                await c.ExecuteAsync(tx.Cmd("""
                    update docs.documents set folder_id = @folderId, updated_at = now(), updated_by = @by,
                      scope_securable_id = case when securable_id is not null then securable_id else docs.folder_scope(@folderId) end
                    where id = @documentId
                    """, new { folderId, documentId, by = who.User?.Id }, ct));
                if (d.SecurableId is { } s) await LibraryService.Reparent(tx, s, target, ct);
                await audit.Write(who, "documents.moved", "document", documentId.ToString(), new { d.Name, from = d.FolderId, to = folderId }, lib.WorkspaceId, tx, ct);
            }, ct);
        }
        catch (PostgresException e) when (e.SqlState == "23505")
        {
            throw ApiException.Conflict($"سندی با نام «{doc.Name}» در پوشهٔ مقصد هست.", "exists");
        }
        access.InvalidateSecurables();
    }

    public async Task Delete(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.DeleteItems, ct, "برای حذف سند دسترسی «حذف» لازم است.");
        await db.Tx(async (c, tx) =>
        {
            await LibraryService.RequireWritable(tx, lib, ct);
            var d = await c.QueryFirstAsync<DocumentRow>(tx.Cmd("select * from docs.documents where id = @documentId for update", new { documentId }, ct));
            if (d.CheckedOutBy is { } holder && holder != who.User?.Id) await CheckOutRule(c, tx, d, lib.Parsed, who, ct);
            // a deleted document starts in the library's bin (the first stage)
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set deleted_at = now(), deleted_by = @by, delete_batch = @batch, purged_at = null, purged_by = null,
                  checked_out_by = null, checked_out_at = null
                where id = @documentId
                """, new { documentId, by = who.User?.Id, batch = Guid.CreateVersion7() }, ct));
            await audit.Write(who, "documents.deleted", "document", documentId.ToString(), new { d.Name, d.FolderId }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>The document's own securable (inheriting at first) for unique permissions.</summary>
    public async Task<Guid> EnsureSecurable(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        if (doc.SecurableId is { } existing) return existing;
        var parent = await docAccess.FolderSecurable(doc.FolderId, lib, ct);
        var mine = await access.Effective(who, parent, ct);
        if (!mine.Has(Perm.ManagePermissions) && !mine.Has(Perm.ShareItems)) throw ApiException.Forbidden("برای تعیین دسترسی این سند دسترسی «مدیریت دسترسی» لازم است.");
        var sid = await db.Tx(async (c, tx) =>
        {
            var current = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select securable_id from docs.documents where id = @documentId for update", new { documentId }, ct));
            if (current is { } already) return already;
            var s = await securables.Create(tx, "document", parent, doc.Name, who.User?.Id, lib.WorkspaceId, ct: ct);
            await AiGovernance.Label(tx, s, lib, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.documents set securable_id = @s, scope_securable_id = @s where id = @documentId", new { s, documentId }, ct));
            await audit.Write(who, "documents.securable", "document", documentId.ToString(), new { securable = s, doc.Name }, lib.WorkspaceId, tx, ct);
            return s;
        }, ct);
        access.InvalidateSecurables();
        return sid;
    }

    public async Task Reindex(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, visible) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct);
        await db.Tx(async (c, tx) =>
        {
            foreach (var v in new[] { doc.CurrentVersionId, doc.PublishedVersionId }.Where(v => v is not null).Distinct())
                await Enqueue(tx, v!.Value, who, false, ct);
            await audit.Write(who, "documents.reindexed", "document", documentId.ToString(), new { doc.Name }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Summarize(UserContext who, Guid documentId, CancellationToken ct = default)
    {
        var (doc, lib, _) = await LoadVisible(who, documentId, ct);
        await docAccess.Demand(who, doc, lib, Perm.EditItems, ct, "برای ساخت خلاصه دسترسی «ویرایش» لازم است.");
        await libraries.RequireWritableNow(lib, ct);
        if (await docAccess.AiRefusal(who, lib, ct) is { } why) throw ApiException.BadRequest(why, "ai_disabled");
        await db.Tx(async (_, tx) =>
        {
            await queue.Enqueue(Lanes.Ai, SummaryJob.KindName, new { documentId, force = true }, new EnqueueOptions(OwnerId: who.User?.Id, DedupeKey: "docs.summarize:" + documentId, Admit: true), tx, ct);
            await audit.Write(who, "documents.summary_requested", "document", documentId.ToString(), new { doc.Name, version = doc.VersionLabel }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ metadata validation

    public static List<string> CleanTags(IEnumerable<string>? tags) =>
        (tags ?? []).Select(t => PersianText.Clean(t).Trim().TrimStart('#')).Where(t => t.Length is > 0 and <= 50)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToList();

    public const string PublishNeedsMetadata = "پیش از انتشار، مشخصات لازم سند را پر کنید.";

    /// <summary>Whether readers could see the document's metadata: it has a published version, or one waits for approval.
    /// Such a document keeps every required column; a draft never published may lack them until it is published.</summary>
    public static bool ReadersSee(DocumentRow d) => d.PublishedVersionId is not null || d.Status == DocStatus.Pending;

    /// <summary>A version readers could see (published, or sent for approval) needs every required column: 422 naming the empty ones.</summary>
    public static void RequireComplete(LibrarySettings s, JsonObject? metadata)
    {
        var errors = s.Columns.Where(c => c.Required && ConditionEvaluator.IsBlank(metadata?[c.Key]))
            .ToDictionary(c => c.Key, c => new[] { $"«{c.Label}» لازم است." });
        if (errors.Count > 0) throw ApiException.Validation(errors, PublishNeedsMetadata);
    }

    /// <summary>The values of an upload, with each column's default where it left the column empty.</summary>
    public static JsonObject WithDefaults(LibrarySettings s, JsonObject? input)
    {
        var merged = input?.DeepClone().AsObject() ?? new JsonObject();
        foreach (var col in s.Columns)
            if (!ConditionEvaluator.IsBlank(col.Default) && ConditionEvaluator.IsBlank(merged[col.Key])) merged[col.Key] = col.Default!.DeepClone();
        return merged;
    }

    /// <summary>A refusal as one line, as the web's errorMessage shows it: the message and the reasons per field.</summary>
    public static string Describe(ApiException e) =>
        e.Errors is { Count: > 0 } errors ? string.Join(" ", [e.Message, .. errors.Values.SelectMany(x => x)]) : e.Message;

    /// <summary>Values of the library's columns, typed and checked (unknown keys dropped); errors per column.</summary>
    public static JsonObject ValidateMetadata(LibrarySettings s, JsonObject? input, bool requireAll)
    {
        var result = new JsonObject();
        var errors = new Dictionary<string, string[]>();
        foreach (var col in s.Columns)
        {
            var raw = input?[col.Key];
            if (ConditionEvaluator.IsBlank(raw))
            {
                if (requireAll && col.Required) errors[col.Key] = [$"«{col.Label}» لازم است."];
                continue;
            }
            var (value, error) = Coerce(col, raw!);
            if (error is not null) errors[col.Key] = [$"«{col.Label}»: {error}"];
            else result[col.Key] = value;
        }
        if (errors.Count > 0) throw ApiException.Validation(errors, "مشخصات سند درست نیست.");
        return result;
    }

    /// <summary>A value of a column as stored (the form renderer's shape), or why it is not one.</summary>
    internal static (JsonNode? Value, string? Error) Coerce(ColumnDef col, JsonNode raw)
    {
        var str = ConditionEvaluator.Str(raw).Trim();
        switch (col.Type)
        {
            case "number" or "currency" or "percent" or "rating" or "slider":
                return ConditionEvaluator.Num(raw) is { } n ? (JsonValue.Create(n), null) : (null, "عدد معتبر نیست.");
            case "date":
            {
                // as JalaliDateInput keeps it: the Gregorian day "yyyy-mm-dd" (Jalali «۱۴۰۵/۰۱/۰۱» accepted too); a time is the
                // Tehran day it falls on — its own day when it names no zone — never the server machine's
                if (Jalali.TryParse(str, out var j) && !str.Contains('T')) return (JsonValue.Create(Jalali.ToTehran(j).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), null);
                return TehranClock.TryParseInstant(PersianText.ToLatinDigits(str), out var g)
                    ? (JsonValue.Create(Jalali.ToTehran(g).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), null) : (null, "تاریخ معتبر نیست.");
            }
            case "datetime":
            {
                // the instant: Tehran's wall clock when the text names no zone, as JalaliDateInput types it
                if (Jalali.TryParse(str, out var j) && !str.Contains('T')) return (JsonValue.Create(j.ToString("O", CultureInfo.InvariantCulture)), null);
                return TehranClock.TryParseInstant(PersianText.ToLatinDigits(str), out var g)
                    ? (JsonValue.Create(g.ToString("O", CultureInfo.InvariantCulture)), null) : (null, "تاریخ معتبر نیست.");
            }
            case "time":
                return TimeOnly.TryParse(PersianText.ToLatinDigits(str), CultureInfo.InvariantCulture, out var t) ? (JsonValue.Create(t.ToString("HH:mm")), null) : (null, "ساعت معتبر نیست.");
            case "checkbox" or "switch":
                return raw is JsonValue jv && jv.TryGetValue<bool>(out var b) ? (JsonValue.Create(b), null)
                    : str is "true" or "1" ? (JsonValue.Create(true), null) : str is "false" or "0" ? (JsonValue.Create(false), null) : (null, "مقدار بله/خیر معتبر نیست.");
            case "select" or "radio":
                return col.Options!.Any(o => o.Value == str) ? (JsonValue.Create(str), null) : (null, "گزینه معتبر نیست.");
            case "multiselect" or "checkboxes":
            {
                var list = raw is JsonArray arr ? arr.Select(x => ConditionEvaluator.Str(x)).ToList() : [str];
                if (list.Any(v => !col.Options!.Any(o => o.Value == v))) return (null, "گزینه معتبر نیست.");
                return (new JsonArray(list.Distinct().Select(v => (JsonNode?)JsonValue.Create(v)).ToArray()), null);
            }
            case "user" or "group" or "orgUnit":
                return Principal(raw, col.Type) is { } one ? (one, null) : (null, "شناسه معتبر نیست.");
            case "users":
            {
                var items = (raw is JsonArray arr ? arr.ToList() : [raw]).Select(x => Principal(x, "user")).ToList();
                if (items.Any(x => x is null)) return (null, "شناسه معتبر نیست.");
                return (new JsonArray(items.DistinctBy(x => x!["id"]!.GetValue<string>()).Select(x => (JsonNode?)x).ToArray()), null);
            }
            case "email":
                return str.Contains('@') && str.Length <= 200 ? (JsonValue.Create(str), null) : (null, "ایمیل معتبر نیست.");
            case "mobile":
                return IranValidators.Mobile(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str)), null) : (null, "شمارهٔ همراه معتبر نیست.");
            case "nationalCode":
                return IranValidators.NationalCode(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str)), null) : (null, "کد ملی معتبر نیست.");
            case "legalId":
                return IranValidators.LegalNationalId(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str)), null) : (null, "شناسهٔ ملی معتبر نیست.");
            case "sheba":
                return IranValidators.Sheba(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str).ToUpperInvariant()), null) : (null, "شبا معتبر نیست.");
            case "card":
                return IranValidators.CardNumber(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str)), null) : (null, "شمارهٔ کارت معتبر نیست.");
            case "postalCode":
                return IranValidators.PostalCode(str) ? (JsonValue.Create(PersianText.ToLatinDigits(str)), null) : (null, "کد پستی معتبر نیست.");
            default:
                return str.Length > 4000 ? (null, "متن بیش از حد طولانی است.") : (JsonValue.Create(str), null);
        }
    }

    /// <summary>A person/group/unit value as the form renderer's PrincipalPicker keeps it ({type, id, name}); a bare id is accepted.</summary>
    private static JsonObject? Principal(JsonNode? raw, string columnType)
    {
        var type = columnType switch { "group" => "group", "orgUnit" => "org_unit", _ => "user" };
        string? id = raw is JsonObject o ? o["id"]?.ToString() : ConditionEvaluator.Str(raw);
        if (!Guid.TryParse(id, out var g)) return null;
        return new JsonObject
        {
            ["type"] = type,
            ["id"] = g.ToString(),
            ["name"] = raw is JsonObject o2 ? o2["name"]?.ToString() ?? "" : "",
            ["detail"] = raw is JsonObject o3 ? o3["detail"]?.ToString() : null,
        };
    }

    // ------------------------------------------------------------------------------------------ lists

    /// <summary>
    /// The words of a document a person may find it by, in a query over a read scope (<see cref="ReadScope.Joins"/>: vis.vid
    /// is the version they read): the summary in d.search is of one version (summary_version_id), so its words count only
    /// for people who read that version, as the document page shows it only to them — a draft's summary never finds the
    /// version published after it (until the summary is made again); everyone else matches the document's own words
    /// (d.search_base: name, title, tags, metadata), those the summary repeats included.
    /// </summary>
    public const string WordsSql = "(case when d.summary_version_id = vis.vid then d.search else d.search_base end)";

    /// <summary>The documents list's text search (@q: <see cref="DocText.IndexNormalize"/> of the text): the words
    /// (<see cref="WordsSql"/>), a part of the file name, or the content of the version the person reads. The header
    /// search (Modules/Search) finds documents by the same rule.</summary>
    public const string TextMatchSql = $"""
        ({WordsSql} @@ core.fa_tsquery(@q)
         or docs.index_text(d.name) like '%' || @q || '%'
         or exists (select 1 from docs.chunks c where c.version_id = vis.vid and c.tsv @@ core.fa_tsquery(@q)))
        """;

    public async Task<Paged<JsonObject>> List(UserContext who, Guid libraryId, ListQuery q, CancellationToken ct = default)
    {
        var lib = await libraries.Library(libraryId, ct);
        var scope = await docAccess.Scope(who, [lib], ct: ct);
        var p = new PageQuery(q.Page, q.PageSize);
        var args = scope.Args(new { lib = lib.Id, folderId = q.FolderId, limit = p.SafeSize, offset = p.Offset });
        var where = new List<string> { scope.Where, "d.library_id = @lib" };
        if (q.Recursive && q.FolderId is not null) where.Add("d.folder_id in (select f.id from docs.folders f where @folderId = any(f.path))");
        else if (!q.Recursive || q.FolderId is not null) where.Add("d.folder_id is not distinct from @folderId");
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            args.Add("q", DocText.IndexNormalize(q.Q));
            where.Add(TextMatchSql);
        }
        if (!string.IsNullOrWhiteSpace(q.Tags))
        {
            args.Add("tags", q.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            where.Add("d.tags && @tags::text[]");
        }
        // status, size, file type and time are those of the version the person reads (DocAccess.ReadField), as the rows
        // show them: a reader of the published version neither finds nor orders by a newer draft's
        string Read(string field) => DocAccess.ReadField(field, lib.Parsed)!.Value.Sql;
        if (!string.IsNullOrWhiteSpace(q.Status))
        {
            args.Add("status", q.Status);
            where.Add($"{Read("status")} = @status");
        }
        if (!string.IsNullOrWhiteSpace(q.Filter))
        {
            JsonNode? cond;
            try { cond = JsonNode.Parse(q.Filter); } catch (JsonException) { throw ApiException.BadRequest("فیلتر معتبر نیست."); }
            if (Condition.Validate(cond, f => DocAccess.ReadField(f, lib.Parsed) is not null) is { Count: > 0 } errs) throw ApiException.BadRequest(string.Join(" ", errs));
            var principals = who.User is null ? null : await access.Principals(who.User.Id, ct);
            var ctx = principals?.Context(who.Ip) ?? new ConditionContext { NowUtc = DateTime.UtcNow };
            where.Add(new ConditionSql(f => DocAccess.ReadField(f, lib.Parsed), ctx, args, "flt").Compile(cond));
        }
        var order = (q.Sort ?? "name") switch
        {
            "updatedAt" => Read("updatedAt"),
            "createdAt" => "d.created_at",
            "size" => Read("size"),
            "title" => "coalesce(d.title, d.name)",
            "status" => Read("status"),
            var key when lib.Parsed.Columns.Any(c => c.Key == key) => Read(key),
            _ => "lower(d.name)",
        } + (q.Desc ? " desc nulls last" : " asc nulls last");
        var sqlWhere = string.Join(" and ", where);
        var items = await db.Rows($"""
            select d.id, d.library_id, d.folder_id, d.name, d.title, d.extension, d.status, d.version_label, d.metadata, d.tags, d.content_type, d.size,
                   d.index_status, d.checked_out_by, co.display_name as checked_out_by_name, d.checked_out_at, d.created_at, d.created_by,
                   cu.display_name as created_by_name, d.updated_at, d.updated_by, uu.display_name as updated_by_name, d.securable_id,
                   (d.securable_id is not null and ds.acl_id = ds.id) as unique_permissions,
                   vis.vid as visible_version_id, vv.label as visible_label, vv.status as visible_status, (vis.vid = d.current_version_id) as sees_current,
                   vv.size as visible_size, vv.content_type as visible_content_type, vv.index_status as visible_index_status,
                   vv.created_at as visible_created_at, vv.created_by as visible_created_by, vu.display_name as visible_created_by_name
            from docs.documents d {scope.Joins}
            left join docs.document_versions vv on vv.id = vis.vid left join iam.users vu on vu.id = vv.created_by
            left join iam.users co on co.id = d.checked_out_by left join iam.users cu on cu.id = d.created_by left join iam.users uu on uu.id = d.updated_by
            where {sqlWhere}
            order by {order}, d.id
            limit @limit offset @offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from docs.documents d {scope.Joins} where {sqlWhere}", args, ct);
        // each row's rights codes, decided as the server decides each action on that document (DocAccess.Codes: row
        // filters over the version the person reads for the rights used on it, over the document itself for the others) -
        // the row's menu offers what the document page offers
        var ids = items.Select(it => Guid.Parse(it["id"]!.ToString())).ToArray();
        var docs = ids.Length == 0 ? [] : (await db.Query<DocumentRow>("select * from docs.documents where id = any(@ids)", new { ids }, ct)).ToDictionary(x => x.Id);
        var readIds = items.Select(it => it["visibleVersionId"]?.ToString()).OfType<string>().Select(Guid.Parse).Distinct().ToArray();
        var reads = readIds.Length == 0 ? [] : (await db.Query<(Guid Id, string? Status, long? Size, string? ContentType, DateTime? CreatedAt, Guid? CreatedBy)>("""
            select id, status, size, content_type, created_at, created_by from docs.document_versions where id = any(@readIds)
            """, new { readIds }, ct)).ToDictionary(x => x.Id, x => new DocAccess.ReadVersion(x.Id, x.Status, x.Size, x.ContentType, x.CreatedAt, x.CreatedBy));
        var archived = items.Count > 0 && await WorkspaceGuard.ArchivedName(db, lib.WorkspaceId, ct) is not null;
        foreach (var it in items)
        {
            var d = docs[Guid.Parse(it["id"]!.ToString())];
            var read = it["visibleVersionId"]?.ToString() is { } vid ? reads.GetValueOrDefault(Guid.Parse(vid)) : null;
            var codes = DocAccess.Offered(await docAccess.Codes(who, d, lib, () => Task.FromResult(DocAccess.VersionReadOf(d, read)), ct), archived);
            it["permissions"] = new JsonArray(codes.Select(c => (JsonNode?)c).ToArray());
            it["makerChecker"] = codes.Contains("approve") && it["seesCurrent"]?.GetValue<bool>() == true
                ? await MakerChecker(who, d.Status, read?.CreatedBy, ct) : null;
        }
        // readers who see the published version get its label, status, file and author's time (not the draft's)
        string[] versionFields = ["visibleSize", "visibleContentType", "visibleIndexStatus", "visibleCreatedAt", "visibleCreatedBy", "visibleCreatedByName"];
        foreach (var it in items)
        {
            if (it["seesCurrent"]?.GetValue<bool>() == false)
            {
                it["versionLabel"] = it["visibleLabel"]?.DeepClone();
                it["status"] = it["visibleStatus"]?.DeepClone();
                it["size"] = it["visibleSize"]?.DeepClone();
                it["contentType"] = it["visibleContentType"]?.DeepClone();
                it["indexStatus"] = it["visibleIndexStatus"]?.DeepClone();
                it["updatedAt"] = it["visibleCreatedAt"]?.DeepClone();
                it["updatedBy"] = it["visibleCreatedBy"]?.DeepClone();
                it["updatedByName"] = it["visibleCreatedByName"]?.DeepClone();
            }
            foreach (var k in versionFields) it.Remove(k);
        }
        return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
    }

    /// <summary>Documents and pending approvals of a library visible to the person, counted.</summary>
    public async Task<JsonObject> Stats(UserContext who, LibraryRow lib, CancellationToken ct = default)
    {
        var scope = await docAccess.Scope(who, [lib], ct: ct);
        var r = await db.Row($"""
            select count(*) as documents, count(*) filter (where d.status = 'pending_approval' and vis.vid = d.current_version_id) as pending,
                   count(*) filter (where vv.index_status in ('pending','indexing')) as indexing, count(*) filter (where vv.index_status = 'failed') as failed,
                   coalesce(sum(vv.size), 0) as size
            from docs.documents d {scope.Joins} left join docs.document_versions vv on vv.id = vis.vid
            where d.library_id = @lib and {scope.Where}
            """, scope.Args(new { lib = lib.Id }), ct);
        return r ?? new JsonObject();
    }
}
