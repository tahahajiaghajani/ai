using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Net.Http.Headers;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Documents.Extraction;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Documents;

public sealed record CreateFromBlobs(Guid LibraryId, Guid? FolderId, List<Guid> BlobIds, string? Comment, bool? Publish, bool Replace, JsonObject? Metadata, List<string>? Tags);
public sealed record CheckInRequest(string? Comment, bool? Major);

internal static class LibraryEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/", async (Guid? workspaceId, UserContext who, DocAccess docAccess, AccessService access, Db db, CancellationToken ct) =>
        {
            var libs = await docAccess.Libraries(workspaceId, ct: ct);
            // the global list leaves archived workspaces out; the list of one workspace shows its libraries (read-only)
            var archived = libs.Count == 0 ? [] : (await db.Query<Guid>("select id from core.workspaces where archived_at is not null and id = any(@ids)",
                new { ids = libs.Select(l => l.WorkspaceId).Distinct().ToArray() }, ct)).ToHashSet();
            if (workspaceId is null && archived.Count > 0) libs = libs.Where(l => !archived.Contains(l.WorkspaceId)).ToList();
            var list = new List<JsonObject>();
            foreach (var l in libs)
            {
                var p = await access.Effective(who, l.SecurableId, ct);
                if (!p.Has(Perm.BrowseStructure) && !p.Has(Perm.ViewItems)) continue;
                var json = LibraryJson(l, p, archived.Contains(l.WorkspaceId));
                json["aiOff"] = await docAccess.AiRefusal(who, l, ct);
                list.Add(json);
            }
            if (list.Count > 0)
            {
                var visible = libs.Where(l => list.Any(x => x["id"]!.GetValue<Guid>() == l.Id)).ToList();
                var scope = await docAccess.Scope(who, visible, ct: ct);
                var counts = (await db.Query<(Guid LibraryId, long N)>($"""
                    select d.library_id, count(*) from docs.documents d {scope.Joins} where d.library_id = any(@ids) and {scope.Where} group by d.library_id
                    """, scope.Args(new { ids = visible.Select(l => l.Id).ToArray() }), ct)).ToDictionary(x => x.LibraryId, x => x.N);
                foreach (var x in list) x["documents"] = counts.GetValueOrDefault(x["id"]!.GetValue<Guid>());
                var workspaces = await Workspaces(who, access, db, visible.Select(l => l.WorkspaceId), ct);
                foreach (var (x, l) in list.Zip(visible))
                    if (workspaces.TryGetValue(l.WorkspaceId, out var w)) x["workspace"] = w.DeepClone();
            }
            return Results.Ok(list);
        });

        g.MapPost("/", async (LibraryInput input, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(new { id = await libraries.CreateLibrary(who, input, ct) }));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, LibraryService libraries, DocumentService documents, DocAccess docAccess, AccessService access, Db db,
            CancellationToken ct) =>
        {
            var l = await libraries.Library(id, ct);
            var p = await access.Effective(who, l.SecurableId, ct);
            if (!p.Has(Perm.BrowseStructure) && !p.Has(Perm.ViewItems)) throw ApiException.NotFound("کتابخانه پیدا نشد.");
            var json = LibraryJson(l, p, await WorkspaceGuard.ArchivedName(db, l.WorkspaceId, ct) is not null);
            json["aiOff"] = await docAccess.AiRefusal(who, l, ct);
            json["workspace"] = (await Workspaces(who, access, db, [l.WorkspaceId], ct)).GetValueOrDefault(l.WorkspaceId);
            json["uniquePermissions"] = await access.Securable(l.SecurableId, ct) is { Inherits: false };
            json["stats"] = await documents.Stats(who, l, ct);
            return Results.Ok(json);
        });

        g.MapPut("/{id:guid}", async (Guid id, LibraryUpdate input, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.UpdateLibrary(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        // only the workspace's administrators, who type the library's name («confirm»): it waits in the workspace's bin
        g.MapDelete("/{id:guid}", async (Guid id, string? confirm, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.DeleteLibrary(who, id, confirm, ct);
            return Results.Ok(new { ok = true });
        });

        // the workspace's recycle bin (its administrators): deleted libraries and what the libraries' bins emptied
        g.MapGet("/recycle-bin", async (Guid workspaceId, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(await libraries.WorkspaceBin(who, workspaceId, ct)));

        g.MapPost("/recycle-bin/restore", async (RecycleRequest req, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.WorkspaceRestore(who, req, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/recycle-bin/purge", async (RecycleRequest req, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.WorkspacePurge(who, req, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/reindex", async (Guid id, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(new { queued = await libraries.Reindex(who, id, ct) }));

        // what turning the library's AI on would open up (shown before it is turned on; «مدیریت دسترسی»)
        g.MapGet("/{id:guid}/ai-review", async (Guid id, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(await libraries.AiReview(who, id, ct)));

        g.MapGet("/{id:guid}/folders", async (Guid id, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(await libraries.FolderTree(who, await libraries.Library(id, ct), ct)));

        g.MapPost("/{id:guid}/folders", async (Guid id, FolderInput input, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(new { id = await libraries.CreateFolder(who, id, input, ct) }));

        g.MapPut("/{id:guid}/folders/{folderId:guid}", async (Guid id, Guid folderId, FolderUpdate input, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.UpdateFolder(who, id, folderId, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/{id:guid}/folders/{folderId:guid}", async (Guid id, Guid folderId, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.DeleteFolder(who, id, folderId, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/folders/{folderId:guid}/securable", async (Guid id, Guid folderId, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(new { securableId = await libraries.EnsureFolderSecurable(who, id, folderId, ct) }));

        g.MapGet("/{id:guid}/recycle-bin", async (Guid id, UserContext who, LibraryService libraries, CancellationToken ct) =>
            Results.Ok(await libraries.RecycleBin(who, await libraries.Library(id, ct), ct)));

        g.MapPost("/{id:guid}/recycle-bin/restore", async (Guid id, RecycleRequest req, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.Restore(who, id, req, ct);
            return Results.Ok(new { ok = true });
        });

        // emptied from the library's bin: to the workspace's bin (the second stage)
        g.MapPost("/{id:guid}/recycle-bin/purge", async (Guid id, RecycleRequest req, UserContext who, LibraryService libraries, CancellationToken ct) =>
        {
            await libraries.Purge(who, id, req, ct);
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>Of the given workspaces, those the person may browse ({id, name, key}): a library shared with someone on
    /// its own names no workspace they cannot open.</summary>
    private static async Task<Dictionary<Guid, JsonObject>> Workspaces(UserContext who, AccessService access, Db db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        var result = new Dictionary<Guid, JsonObject>();
        foreach (var w in await db.Rows("select id, name, key, securable_id from core.workspaces where id = any(@ids)", new { ids = ids.Distinct().ToArray() }, ct))
        {
            if (!await access.Has(who, w["securableId"]!.GetValue<Guid>(), Perm.BrowseStructure, ct)) continue;
            w.Remove("securableId");
            result[w["id"]!.GetValue<Guid>()] = w;
        }
        return result;
    }

    /// <param name="archived">its workspace is archived: the library is read-only (<see cref="DocAccess.Offered"/>)</param>
    private static JsonObject LibraryJson(LibraryRow l, Perm p, bool archived) => new()
    {
        ["id"] = l.Id,
        ["workspaceId"] = l.WorkspaceId,
        ["securableId"] = l.SecurableId,
        ["key"] = l.Key,
        ["name"] = l.Name,
        ["description"] = l.Description,
        ["settings"] = SettingsJson(l, p.Has(Perm.ManagePermissions)),
        ["createdAt"] = l.CreatedAt,
        ["permissions"] = new JsonArray(DocAccess.Offered(Perms.Codes(p), archived).Select(c => (JsonNode?)c).ToArray()),
        ["workspaceArchived"] = archived,
    };

    /// <summary>A library's settings as people see them: whom its AI is off for only for those who manage its
    /// permissions (others leave it out of their changes, which keeps it).</summary>
    internal static JsonObject SettingsJson(LibraryRow l, bool managesPermissions)
    {
        var json = l.Parsed.ToJson();
        if (!managesPermissions) json.Remove("aiExcluded");
        return json;
    }
}

internal static class DocumentEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/", async (Guid libraryId, Guid? folderId, bool? recursive, string? q, string? tags, string? status, string? filter, string? sort, bool? desc,
                int? page, int? pageSize, UserContext who, DocumentService documents, CancellationToken ct) =>
            Results.Ok(await documents.List(who, libraryId, new ListQuery(folderId, recursive == true, q, tags, status, filter, sort, desc == true, page ?? 1, pageSize ?? 50), ct)));

        // single or multiple files, streamed (drag & drop uploads one request per file)
        g.MapPost("/upload", async (Guid libraryId, Guid? folderId, bool? replace, bool? publish, HttpRequest req, UserContext who, BlobStore blobs,
            DocumentService documents, CancellationToken ct) =>
        {
            await documents.PrecheckUpload(who, libraryId, folderId, replace == true, ct);
            var r = await Uploads.Read(req, blobs, who.User?.Id, ct);
            if (r.Files.Count == 0) throw ApiException.BadRequest("فایلی ارسال نشده است.");
            var o = Options(r.Fields, replace, publish);
            return Results.Ok(await documents.Upload(who, libraryId, folderId, r.Files.Select(f => (f, (string?)null)).ToList(), o, ct));
        }).DisableAntiforgery();

        // a zip: entries become documents, its folders become folders
        g.MapPost("/upload-zip", async (Guid libraryId, Guid? folderId, bool? replace, bool? publish, HttpRequest req, UserContext who, BlobStore blobs,
            DocumentService documents, LibraryService libraries, SettingsService settings, AuditService audit, CancellationToken ct) =>
        {
            await documents.PrecheckUpload(who, libraryId, folderId, false, ct);
            var lib = await libraries.Library(libraryId, ct);
            var r = await Uploads.Read(req, blobs, who.User?.Id, ct);
            if (r.Files.Count != 1) throw ApiException.BadRequest("یک فایل فشرده (zip) بفرستید.");
            var dirs = new List<string>();
            var entries = await Uploads.Unzip(r.Files[0], blobs, await settings.Get<DocumentSettings>(ct), who.User?.Id, dirs, ct);
            var o = Options(r.Fields, replace, publish);
            var results = await documents.Upload(who, libraryId, folderId, entries, o, ct);
            await audit.Write(who, "documents.zip_uploaded", "library", libraryId.ToString(),
                new { zip = r.Files[0].FileName, folder = folderId, files = entries.Count, created = results.Count(x => x.Outcome != "error") }, lib.WorkspaceId, ct: ct);
            return Results.Ok(results);
        }).DisableAntiforgery();

        // files already uploaded through /api/files (by this person)
        g.MapPost("/", async (CreateFromBlobs input, UserContext who, Db db, DocumentService documents, CancellationToken ct) =>
        {
            var me = who.Require().Id;
            var blobs = (await db.Query<BlobInfo>("select * from core.blobs where id = any(@ids) and created_by = @me", new { ids = input.BlobIds.ToArray(), me }, ct)).ToList();
            if (blobs.Count != input.BlobIds.Distinct().Count()) throw ApiException.BadRequest("فایل‌ها پیدا نشد.");
            var o = new UploadOptions(input.Comment, input.Publish, input.Replace, input.Metadata, input.Tags);
            return Results.Ok(await documents.Upload(who, input.LibraryId, input.FolderId, blobs.Select(b => (b, (string?)null)).ToList(), o, ct));
        });

        // the same columns and tags on many documents: a result per document (saved, or refused with its status and reason)
        g.MapPatch("/bulk", async (BulkUpdate input, UserContext who, DocumentService documents, CancellationToken ct) =>
            Results.Ok(await documents.BulkUpdate(who, input, ct)));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, DocumentService documents, DocAccess docAccess, AccessService access, Db db, CancellationToken ct) =>
            Results.Ok(await Detail(id, who, documents, docAccess, access, db, ct)));

        g.MapPut("/{id:guid}", async (Guid id, DocumentUpdate input, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/move", async (Guid id, MoveRequest req, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Move(who, id, req.FolderId, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/{id:guid}/versions", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
            Results.Ok(await documents.Versions(who, id, ct)));

        g.MapPost("/{id:guid}/versions", async (Guid id, bool? major, HttpRequest req, UserContext who, BlobStore blobs, DocumentService documents, CancellationToken ct) =>
        {
            await documents.PrecheckVersion(who, id, ct);
            var r = await Uploads.Read(req, blobs, who.User?.Id, ct);
            if (r.Files.Count != 1) throw ApiException.BadRequest("یک فایل بفرستید.");
            var v = await documents.AddVersion(who, id, r.Files[0], r.Fields.GetValueOrDefault("comment"), major ?? Bool(r.Fields, "major"), null, false, ct);
            return Results.Ok(new { v.Id, v.Label, v.Status });
        }).DisableAntiforgery();

        g.MapPost("/{id:guid}/versions/{versionId:guid}/restore", async (Guid id, Guid versionId, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            var v = await documents.RestoreVersion(who, id, versionId, ct);
            return Results.Ok(new { v.Id, v.Label, v.Status });
        });

        g.MapDelete("/{id:guid}/versions/{versionId:guid}", async (Guid id, Guid versionId, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.DeleteVersion(who, id, versionId, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/checkout", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.CheckOut(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        // multipart (with the new file) or JSON {comment, major} to release the lock only
        g.MapPost("/{id:guid}/checkin", async (Guid id, HttpRequest req, UserContext who, BlobStore blobs, DocumentService documents, CancellationToken ct) =>
        {
            await documents.PrecheckVersion(who, id, ct);
            BlobInfo? file = null;
            string? comment;
            bool? major;
            if (req.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true)
            {
                var r = await Uploads.Read(req, blobs, who.User?.Id, ct);
                file = r.Files.FirstOrDefault();
                comment = r.Fields.GetValueOrDefault("comment");
                major = Bool(r.Fields, "major");
            }
            else
            {
                var body = req.ContentLength is > 0 ? await req.ReadFromJsonAsync<CheckInRequest>(Json.Options, ct) : null;
                comment = body?.Comment;
                major = body?.Major;
            }
            var v = await documents.CheckIn(who, id, file, comment, major, ct);
            return Results.Ok(new { ok = true, version = v?.Label });
        }).DisableAntiforgery();

        g.MapPost("/{id:guid}/discard-checkout", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.DiscardCheckOut(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/submit", async (Guid id, CommentRequest req, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Submit(who, id, req.VersionId, req.Comment, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/approve", async (Guid id, CommentRequest req, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Approve(who, id, true, req.VersionId, req.Comment, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/reject", async (Guid id, CommentRequest req, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Approve(who, id, false, req.VersionId, req.Comment, ct);
            return Results.Ok(new { ok = true });
        });

        // inline view in the browser: PDF, images and text (other types: GET content for the extracted text). The browser
        // can save and print an original file it shows, so PDF and images need «خروجی و چاپ» like a download (text is
        // what «content» shows anyway). Every request is a read, whatever range it asks for (a range after the first byte
        // is the rest of the file; several ranges are served whole), recorded once per person, version and ten minutes:
        // the PDF viewer's range requests and the page's reloads are one row, not a row each.
        g.MapGet("/{id:guid}/preview", async (Guid id, Guid? versionId, HttpContext http, UserContext who, DocumentService documents, DocAccess docAccess,
            BlobStore blobs, DocumentActivity activity, CancellationToken ct) =>
        {
            var (d, lib, v) = await documents.OpenVersion(who, id, versionId, ct);
            var blob = await blobs.Get(v.BlobId, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
            var name = v.FileName ?? blob.FileName;
            var ext = Path.GetExtension(name).ToLowerInvariant();
            var kind = PreviewKind(ext);
            if (kind == "content" || (kind == "text" && blob.Size > 5 * 1024 * 1024))
                throw new ApiException(415, "no_preview", "پیش‌نمایش این نوع فایل در مرورگر ممکن نیست؛ متن استخراج‌شده را ببینید یا فایل را دریافت کنید.");
            if (kind is "pdf" or "image")
                await docAccess.Demand(who, d, lib, Perm.ExportData, ct, "نمایش فایل اصلی دسترسی «خروجی و چاپ» می‌خواهد؛ متن استخراج‌شده را ببینید.");
            await activity.Read(who, DocumentActivity.Previewed, d, lib, v, new JsonObject { ["blob"] = blob.Id.ToString() }, ct);
            var h = http.Response.Headers;
            h.XFrameOptions = "SAMEORIGIN";
            h.CacheControl = "private, no-store";
            SetDisposition(http, "inline", name);
            if (kind == "pdf")
            {
                h.ContentSecurityPolicy = "frame-ancestors 'self'";
                return Results.File(blobs.Open(await blobs.Here(blob, ct)), "application/pdf", enableRangeProcessing: true);
            }
            if (kind == "image")
            {
                h.ContentSecurityPolicy = "default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; frame-ancestors 'self'; sandbox";
                return Results.File(blobs.Open(await blobs.Here(blob, ct)), BlobStore.Mime(ext), enableRangeProcessing: true);
            }
            h.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'self'; sandbox";
            var text = TextExtractor.Decode(await blobs.ReadAll(blob.Id, ct));
            return Results.Text(text, "text/plain; charset=utf-8");
        });

        g.MapGet("/{id:guid}/download", async (Guid id, Guid? versionId, HttpContext http, UserContext who, DocumentService documents, DocAccess docAccess,
            BlobStore blobs, AuditService audit, CancellationToken ct) =>
        {
            var (d, lib, v) = await documents.OpenVersion(who, id, versionId, ct);
            await docAccess.Demand(who, d, lib, Perm.ExportData, ct, "دسترسی «خروجی و چاپ» (دریافت فایل) را ندارید.");
            var blob = await blobs.Get(v.BlobId, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
            await audit.Write(who, "documents.downloaded", "document", id.ToString(), new { d.Name, version = v.Label, blob = blob.Id }, lib.WorkspaceId, ct: ct);
            http.Response.Headers.CacheControl = "private, no-store";
            // the type of the file's extension (files given through /api/files keep the type their uploader claimed)
            return Results.File(blobs.Open(await blobs.Here(blob, ct)), BlobStore.Mime(Path.GetExtension(v.FileName ?? blob.FileName).ToLowerInvariant()), d.Name, enableRangeProcessing: true);
        });

        // extracted text by chunk (headings and pages) for formats the browser cannot show, and for readers without
        // «خروجی و چاپ»: the whole document's text, so a read is audited like a view of its file (once per person,
        // version and ten minutes)
        g.MapGet("/{id:guid}/content", async (Guid id, Guid? versionId, UserContext who, DocumentService documents, DocumentActivity activity, Db db, CancellationToken ct) =>
        {
            var (d, lib, v) = await documents.OpenVersion(who, id, versionId, ct);
            var chunks = await db.Rows("select ord, heading, page, page_end, content from docs.chunks where version_id = @vid order by ord limit 2000", new { vid = v.Id }, ct);
            if (chunks.Count > 0) await activity.Read(who, DocumentActivity.Viewed, d, lib, v, ct: ct);
            return Results.Ok(new { versionId = v.Id, v.Label, v.IndexStatus, v.IndexError, v.Pages, chunks });
        });

        // who read the document, took its file, changed it or its permissions, had the AI answer from it: for holders of
        // «مشاهدهٔ ممیزی مورد» on it and of «مشاهدهٔ رویدادنگار» (a document they cannot see is not found)
        g.MapGet("/{id:guid}/activity", async (Guid id, int? page, int? pageSize, UserContext who, DocumentService documents, DocumentActivity activity, CancellationToken ct) =>
        {
            var (d, lib, _) = await documents.LoadVisible(who, id, ct);
            return Results.Ok(await activity.List(who, d, lib, new PageQuery(page ?? 1, pageSize ?? 50), ct));
        });

        g.MapPost("/{id:guid}/securable", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
            Results.Ok(new { securableId = await documents.EnsureSecurable(who, id, ct) }));

        g.MapPost("/{id:guid}/summarize", async (Guid id, UserContext who, DocumentService documents, IAiGateway ai, CancellationToken ct) =>
        {
            if (!ai.IsAvailable(AiCapability.Chat)) throw new AiUnavailableException();
            await documents.Summarize(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/reindex", async (Guid id, UserContext who, DocumentService documents, CancellationToken ct) =>
        {
            await documents.Reindex(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }

    private static bool? Bool(Dictionary<string, string> f, string key) =>
        f.TryGetValue(key, out var v) ? v is "true" or "1" or "on" : null;

    private static UploadOptions Options(Dictionary<string, string> f, bool? replace, bool? publish)
    {
        JsonObject? metadata = null;
        if (f.TryGetValue("metadata", out var m) && !string.IsNullOrWhiteSpace(m))
        {
            try { metadata = JsonNode.Parse(m) as JsonObject; }
            catch (JsonException) { throw ApiException.BadRequest("مشخصات (metadata) معتبر نیست."); }
        }
        var tags = f.TryGetValue("tags", out var t) ? t.Split([',', '،'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() : null;
        return new UploadOptions(f.GetValueOrDefault("comment"), publish ?? Bool(f, "publish"), replace ?? Bool(f, "replace") ?? false, metadata, tags, f.GetValueOrDefault("title"));
    }

    private static void SetDisposition(HttpContext http, string type, string fileName)
    {
        var cd = new ContentDispositionHeaderValue(type);
        cd.SetHttpFileName(fileName);
        http.Response.Headers.ContentDisposition = cd.ToString();
    }

    private static async Task<JsonObject> Detail(Guid id, UserContext who, DocumentService documents, DocAccess docAccess, AccessService access, Db db, CancellationToken ct)
    {
        var (d, lib, visible) = await documents.LoadVisible(who, id, ct);
        var json = await db.Row("""
            select d.id, d.library_id, d.folder_id, d.name, d.title, d.extension, d.status, d.version_label, d.metadata, d.tags, d.content_type, d.size,
                   d.index_status, d.index_error, d.checked_out_by, co.display_name as checked_out_by_name, d.checked_out_at, d.created_at, d.created_by,
                   cu.display_name as created_by_name, d.updated_at, d.updated_by, uu.display_name as updated_by_name, d.securable_id,
                   d.current_version_id, d.published_version_id, d.summary, d.summary_version_id, d.summary_at
            from docs.documents d left join iam.users co on co.id = d.checked_out_by left join iam.users cu on cu.id = d.created_by
            left join iam.users uu on uu.id = d.updated_by
            where d.id = @id
            """, new { id }, ct) ?? throw ApiException.NotFound("سند پیدا نشد.");
        var seesCurrent = visible == d.CurrentVersionId;
        json["visibleVersionId"] = visible;
        json["seesCurrent"] = seesCurrent;
        var version = await db.Row("""
            select v.id, v.label, v.status, v.file_name, v.content_type, v.size, v.comment, v.created_at, v.created_by, u.display_name as created_by_name,
                   v.index_status, v.index_error, v.pages, v.approval_comment, v.approved_at, a.display_name as approved_by_name,
                   (select count(*) from docs.chunks c where c.version_id = v.id) as chunks,
                   (select count(*) from docs.chunks c where c.version_id = v.id and c.embedding is not null) as embedded
            from docs.document_versions v left join iam.users u on u.id = v.created_by left join iam.users a on a.id = v.approved_by
            where v.id = @visible
            """, new { visible }, ct);
        json["version"] = version;
        if (!seesCurrent)
        {
            // readers see the published version: its label, status, index state, file and author's time (not the draft's)
            json["versionLabel"] = version?["label"]?.DeepClone();
            json["status"] = version?["status"]?.DeepClone();
            json["indexStatus"] = version?["indexStatus"]?.DeepClone();
            json["indexError"] = version?["indexError"]?.DeepClone();
            json["size"] = version?["size"]?.DeepClone();
            json["contentType"] = version?["contentType"]?.DeepClone();
            json["updatedAt"] = version?["createdAt"]?.DeepClone();
            json["updatedBy"] = version?["createdBy"]?.DeepClone();
            json["updatedByName"] = version?["createdByName"]?.DeepClone();
            json.Remove("currentVersionId");
        }
        if (d.SummaryVersionId != visible) { json["summary"] = null; json["summaryAt"] = null; }
        // a summary being made (queued or running): how many of the parts of the document it has read so far
        json["summarizing"] = await db.Row("""
            select status, (progress->>'done')::int as done, (progress->>'total')::int as total from core.jobs
            where dedupe_key = @key and status in ('queued','running') limit 1
            """, new { key = SummaryJob.KindName + ":" + id }, ct);
        json["library"] = new JsonObject
        {
            ["id"] = lib.Id, ["name"] = lib.Name, ["workspaceId"] = lib.WorkspaceId, ["securableId"] = lib.SecurableId,
            ["settings"] = LibraryEndpoints.SettingsJson(lib, false),
            // why answers and summaries are not offered for this document to this person (null: they are)
            ["aiOff"] = await docAccess.AiRefusal(who, lib, ct),
        };
        json["folderPath"] = d.FolderId is { } fid
            ? new JsonArray((await db.Rows("""
                select f2.id, f2.name from docs.folders f join docs.folders f2 on f2.id = any(f.path) where f.id = @fid order by array_length(f2.path, 1)
                """, new { fid }, ct)).Select(x => (JsonNode)x).ToArray())
            : new JsonArray();
        // a document of an archived workspace is read-only until the workspace is restored
        var archived = await WorkspaceGuard.ArchivedName(db, lib.WorkspaceId, ct) is not null;
        json["library"]!["workspaceArchived"] = archived;
        var codes = DocAccess.Offered(await docAccess.Codes(who, d, lib, ct), archived);
        json["permissions"] = new JsonArray(codes.Select(c => (JsonNode?)c).ToArray());
        // the author of the pending version may hold «تأیید محتوا» and still not decide on it (DocumentService.MakerChecker)
        json["makerChecker"] = codes.Contains("approve") && seesCurrent
            ? await documents.MakerChecker(who, d.Status, Guid.TryParse(version?["createdBy"]?.ToString(), out var author) ? author : null, ct) : null;
        json["effectiveSecurableId"] = DocAccess.EffectiveSecurable(d, lib);
        json["uniquePermissions"] = d.SecurableId is { } s && await access.Securable(s, ct) is { Inherits: false };
        var preview = PreviewKind((d.Extension ?? "").ToLowerInvariant());
        if (preview is "pdf" or "image" && !codes.Contains("export"))
        {
            // the original file only with «خروجی و چاپ» (see preview): the extracted text instead
            preview = "content";
            json["previewRestricted"] = true;
        }
        json["preview"] = preview;
        return json;
    }

    /// <summary>How the browser shows a file: pdf, image, text, or content (the extracted text).</summary>
    private static string PreviewKind(string ext) =>
        ext == ".pdf" ? "pdf" : TextExtractor.IsImage(ext) && ext is not (".tif" or ".tiff" or ".heic") ? "image"
        : TextExtractor.TextExtensions.Contains(ext) ? "text" : "content";
}

internal static class RagEndpoints
{
    public static void Map(RouteGroupBuilder g)
    {
        g.MapGet("/status", (IAiGateway ai) => Results.Ok(new
        {
            chat = ai.IsAvailable(AiCapability.Chat),
            embed = ai.IsAvailable(AiCapability.Embed),
            rerank = ai.IsAvailable(AiCapability.Rerank),
            embeddingModel = ai.EmbeddingModel,
        }));

        g.MapGet("/search", async (string q, Guid? workspaceId, string? libraryIds, Guid? folderId, Guid? documentId, string? tags, int? limit,
            UserContext who, Retriever retriever, CancellationToken ct) =>
        {
            who.Require();
            var libs = libraryIds?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => Guid.TryParse(x, out var g0) ? g0 : Guid.Empty).Where(x => x != Guid.Empty).ToArray();
            var r = await retriever.Search(who, q, new SearchScope(workspaceId, libs is { Length: > 0 } ? libs : null, folderId, documentId,
                tags?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)), limit ?? 10, forAi: false, ct: ct);
            return Results.Ok(new
            {
                found = r.Found,
                vector = r.VectorUsed,
                reranked = r.Reranked,
                terms = r.Terms.Select(t => t.Word),
                results = r.Passages.Select(p => new
                {
                    p.ChunkId, p.DocumentId, p.VersionId, p.LibraryId, library = p.LibraryName, title = p.DisplayTitle, name = p.DocumentName,
                    version = p.VersionLabel, p.Heading, p.Page, p.PageEnd, p.Snippet, relevance = Math.Round(p.Relevance, 3), score = Math.Round(p.Score, 4),
                    ranks = p.Ranks,
                }),
            });
        });

        g.MapPost("/ask", async (AskRequest req, HttpContext http, UserContext who, RagService rag) => await rag.Ask(http, who, req)).DisableAntiforgery();

        g.MapGet("/conversations", async (Guid? documentId, UserContext who, RagService rag, CancellationToken ct) =>
            Results.Ok(await rag.Conversations(who, documentId, ct)));

        g.MapGet("/conversations/{id:guid}", async (Guid id, UserContext who, RagService rag, CancellationToken ct) =>
            Results.Ok(await rag.Conversation(who, id, ct)));

        g.MapPut("/conversations/{id:guid}", async (Guid id, ConversationUpdate req, UserContext who, RagService rag, CancellationToken ct) =>
        {
            await rag.Rename(who, id, req.Title, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/conversations/{id:guid}", async (Guid id, UserContext who, RagService rag, CancellationToken ct) =>
        {
            await rag.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/messages/{id:guid}/feedback", async (Guid id, FeedbackRequest req, UserContext who, RagService rag, CancellationToken ct) =>
        {
            await rag.Feedback(who, id, req, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
