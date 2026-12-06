using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>Files to attach to a record: uploaded first through /api/files.</summary>
public sealed record AttachInput(List<Guid>? BlobIds);

/// <summary>
/// Files attached to a record without a file field — its «پیوست‌ها»: dropped, chosen or pasted screenshots — and to its
/// comments (forms.record_attachments, docs/spec/WORK.md §D). Attaching needs what writing a comment needs (Comment, or
/// owning the record) or editing the record (<see cref="RecordSecurity.CanEdit"/>: EditItems, and ManageLists on a process
/// case's record); the files are the attacher's own uploads, checked again by <see cref="BlobStore.Attachable"/>. A
/// record's file is removed by whoever attached it (while they may still attach) or by someone who may edit the record;
/// a comment's files go with the comment. Attaching and removing are rows of the record's
/// history (action attach / detach under <see cref="AttachmentsKey"/>, which the watchers hear of) and of the audit. The
/// record's readers see its files — a comment's only while the comment stands, an internal comment's only through the
/// record's permissions — and <see cref="FormBlobAccess"/> serves them on the same terms.
/// </summary>
public sealed partial class RecordStore
{
    /// <summary>The history key of attaching and removing files: {from: the files removed, to: the files attached}, each
    /// {id (its blob), name, size, contentType} as a file field's value.</summary>
    public const string AttachmentsKey = "$attachments";
    public const string AttachmentsLabel = "پیوست‌ها";

    /// <summary>At most this many files in one request (and on one comment).</summary>
    public const int MaxFilesPerAttach = 20;

    /// <summary>At most this many files attached to one record, its comments' included.</summary>
    public const int MaxRecordAttachments = 500;

    /// <summary>Attaching files to the record (not deleted): what a comment needs (<see cref="RecordSecurity.CanComment"/>:
    /// owning it, or Comment on this record with its row filters), or editing it as the record page allows
    /// (<see cref="RecordSecurity.CanEdit"/>).</summary>
    private async Task<bool> MayAttach(UserContext who, FormRow form, ParsedSchema current, RecordRow row, CancellationToken ct)
    {
        if (row.DeletedAt is not null) return false;
        return await security.CanComment(who, form, current, row, ct: ct) || await security.CanEdit(who, form, current, row, ct: ct);
    }

    /// <summary>The files of one request, each once: none allowed unless <paramref name="required"/>.</summary>
    private static List<Guid> FileIds(List<Guid>? ids, string key, bool required)
    {
        var list = (ids ?? []).Distinct().ToList();
        if (required && list.Count == 0) throw Invalid(key, "فایلی انتخاب نشده است.");
        if (list.Count > MaxFilesPerAttach) throw Invalid(key, $"در هر بار حداکثر {FormValidator.FaNum(MaxFilesPerAttach)} فایل پیوست می‌شود.");
        return list;
    }

    private static JsonObject FileJson(Guid blobId, string name, long size, string contentType) =>
        new() { ["id"] = blobId.ToString(), ["name"] = name, ["size"] = size, ["contentType"] = contentType };

    private static Jsonb HistoryChange(JsonNode? from, JsonNode? to) =>
        new(new JsonObject { [AttachmentsKey] = new JsonObject { ["from"] = from, ["to"] = to } });

    /// <summary>
    /// The files of a record the person may read: those attached to it and those of the comments they read (none of a
    /// deleted comment, an internal comment's only through the record's permissions), oldest first, each with who added
    /// it, its comment and whether this person may remove it (canRemove: a record's file, by its attacher who may still
    /// attach, or by someone who may edit the record — <see cref="RecordSecurity.CanEdit"/>, as the record page decides it).
    /// </summary>
    public async Task<List<JsonObject>> Attachments(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        var (row, _, _) = await Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var staff = await security.CanReadInternal(who, form, current, recordId, ct: ct);
        var mayAttach = await MayAttach(who, form, current, row, ct);
        var editor = await security.CanEdit(who, form, current, row, ct: ct);
        var items = await db.Rows("""
            select a.id, a.blob_id, b.file_name as name, b.size, b.content_type, a.comment_id, coalesce(c.visibility = 'internal', false) as internal,
                   a.added_by, u.display_name as added_by_name, a.added_at, coalesce(a.added_by = @me, false) as mine
            from forms.record_attachments a
            join core.blobs b on b.id = a.blob_id
            left join forms.record_comments c on c.id = a.comment_id
            left join iam.users u on u.id = a.added_by
            where a.record_id = @recordId and a.removed_at is null
              and (a.comment_id is null or (c.deleted_at is null and (@staff or c.visibility = 'public')))
            order by a.added_at, a.id
            """, new { recordId, staff, me = who.Id }, ct);
        foreach (var a in items)
            a["canRemove"] = a["commentId"] is null && (editor || (a["mine"]!.GetValue<bool>() && mayAttach));
        return items;
    }

    /// <summary>
    /// Attaches files the person uploaded to the record itself (not to a comment): they must read it and may attach to it
    /// (<see cref="MayAttach"/>), at most <see cref="MaxFilesPerAttach"/> at a time, each passing
    /// <see cref="BlobStore.Attachable"/> — all or none. A file already attached here stays as it is. Returns how many were
    /// attached.
    /// </summary>
    public async Task<int> Attach(UserContext who, FormRow form, Guid recordId, AttachInput input, CancellationToken ct = default)
    {
        var me = who.Require().Id;
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        if (!await MayAttach(who, form, current, row, ct)) throw ApiException.Forbidden("اجازهٔ پیوست فایل به این رکورد را ندارید.");
        var files = await blobStore.Attachable(FileIds(input.BlobIds, "blobIds", required: true), me, ct);
        return await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var (version, added) = await AddAttachments(tx, recordId, null, files, me, ct);
            if (added.Count == 0) return 0;
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_history (record_id, version, action, changes, changed_by) values (@recordId, @version, 'attach', @changes, @me)
                """, new { recordId, version, changes = HistoryChange(null, new JsonArray(added.Select(f => (JsonNode?)FileJson(f.Id, f.FileName, f.Size, f.ContentType)).ToArray())), me }, ct));
            await audit.Write(who, "record.attachment_added", "record", recordId.ToString(),
                new { form = form.Key, row.Number, files = added.Select(f => f.FileName).ToArray() }, form.WorkspaceId, tx, ct);
            return added.Count;
        }, ct);
    }

    /// <summary>
    /// The rows of files attached to the record or to one of its comments, after locking the record (attaching to one
    /// record runs one at a time, so <see cref="MaxRecordAttachments"/> holds; a record deleted meanwhile is not found). A
    /// file already attached to the record (to it or to one of its comments) is left out of the record's files; a comment
    /// carrying one is refused (422 naming it, the comment rolled back with the transaction), since it would stand without
    /// a file its writer sent — a comment of files alone with neither text nor file, or a resent comment stored twice.
    /// Returns the record's version (its history row's; attaching does not change the record) and the files attached.
    /// </summary>
    private static async Task<(int Version, List<BlobInfo> Added)> AddAttachments(NpgsqlTransaction tx, Guid recordId, Guid? commentId,
        IReadOnlyList<BlobInfo> files, Guid me, CancellationToken ct)
    {
        var c = tx.Connection!;
        var version = await c.ExecuteScalarAsync<int?>(tx.Cmd("select version from forms.records where id = @recordId and deleted_at is null for update",
            new { recordId }, ct)) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        var live = await c.ExecuteScalarAsync<long>(tx.Cmd("select count(*) from forms.record_attachments where record_id = @recordId and removed_at is null",
            new { recordId }, ct));
        if (live + files.Count > MaxRecordAttachments)
            throw Invalid(commentId is null ? "blobIds" : "attachments",
                $"هر رکورد حداکثر {FormValidator.FaNum(MaxRecordAttachments)} پیوست دارد؛ پیش از افزودن، پیوست‌های کهنه را بردارید.");
        var inserted = (await c.QueryAsync<Guid>(tx.Cmd("""
            insert into forms.record_attachments (id, record_id, comment_id, blob_id, added_by)
            select t.id, @recordId, @commentId, t.blob, @me from unnest(@ids::uuid[], @blobs::uuid[]) with ordinality as t(id, blob, n)
            order by t.n
            on conflict do nothing
            returning blob_id
            """, new { recordId, commentId, me, ids = files.Select(_ => Guid.CreateVersion7()).ToArray(), blobs = files.Select(f => f.Id).ToArray() }, ct))).ToHashSet();
        if (commentId is not null && inserted.Count < files.Count)
        {
            var already = files.Where(f => !inserted.Contains(f.Id)).Select(f => $"«{f.FileName}»").ToList();
            throw Invalid("attachments", already.Count == 1
                ? $"{already[0]} پیش‌تر به این رکورد پیوست شده است؛ آن را از نظر بردارید."
                : $"{string.Join("، ", already)} پیش‌تر به این رکورد پیوست شده‌اند؛ آن‌ها را از نظر بردارید.");
        }
        return (version, files.Where(f => inserted.Contains(f.Id)).ToList());
    }

    private sealed class AttachmentRow
    {
        public Guid BlobId { get; set; }
        public Guid? CommentId { get; set; }
        public string? Visibility { get; set; }
        public Guid? AddedBy { get; set; }
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string ContentType { get; set; } = "";
    }

    /// <summary>
    /// Removes a file attached to the record: whoever attached it, while they may still attach to the record, or someone who
    /// may edit the record (<see cref="RecordSecurity.CanEdit"/>: on a process case's record, who manages the list). A
    /// comment's file goes only with its comment. The row stays (removed_at, removed_by) and the
    /// removal is a row of the record's history and of the audit; the file is no longer served. A file of an internal
    /// comment is «not found» for people who may not read it.
    /// </summary>
    public async Task Detach(UserContext who, FormRow form, Guid recordId, Guid attachmentId, CancellationToken ct = default)
    {
        var me = who.Require().Id;
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var a = await db.One<AttachmentRow>("""
            select a.blob_id, a.comment_id, c.visibility, a.added_by, b.file_name, b.size, b.content_type
            from forms.record_attachments a join core.blobs b on b.id = a.blob_id left join forms.record_comments c on c.id = a.comment_id
            where a.id = @attachmentId and a.record_id = @recordId and a.removed_at is null and (a.comment_id is null or c.deleted_at is null)
            """, new { attachmentId, recordId }, ct);
        if (a is null || (a.Visibility == "internal" && !await security.CanReadInternal(who, form, current, recordId, ct: ct)))
            throw ApiException.NotFound("پیوست پیدا نشد.");
        if (a.CommentId is not null) throw ApiException.Forbidden("فایل یک نظر با حذف همان نظر برداشته می‌شود.");
        if (!await security.CanEdit(who, form, current, row, ct: ct) && !(a.AddedBy == me && await MayAttach(who, form, current, row, ct)))
            throw ApiException.Forbidden("فقط کسی که فایل را پیوست کرده یا ویرایشگر رکورد می‌تواند آن را بردارد.");
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var version = await c.ExecuteScalarAsync<int?>(tx.Cmd("select version from forms.records where id = @recordId and deleted_at is null for update",
                new { recordId }, ct)) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
            // removed meanwhile by someone else
            if (await c.ExecuteAsync(tx.Cmd("update forms.record_attachments set removed_at = now(), removed_by = @me where id = @attachmentId and removed_at is null",
                    new { attachmentId, me }, ct)) == 0)
                throw ApiException.NotFound("پیوست پیدا نشد.");
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_history (record_id, version, action, changes, changed_by) values (@recordId, @version, 'detach', @changes, @me)
                """, new { recordId, version, changes = HistoryChange(new JsonArray(FileJson(a.BlobId, a.FileName, a.Size, a.ContentType)), null), me }, ct));
            await audit.Write(who, "record.attachment_removed", "record", recordId.ToString(),
                new { form = form.Key, row.Number, file = a.FileName, attachment = attachmentId, addedBy = a.AddedBy }, form.WorkspaceId, tx, ct);
        }, ct);
    }
}
