using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Modules.Documents;

/// <summary>
/// A document's activity: what people did with it — read it, took its file, changed it or its permissions, had the AI
/// answer from it — as the audit log holds it (the rows of the document and of its own securable), for its «فعالیت» tab.
/// Reads are recorded once per person, version and <see cref="ReadWindow"/>, so a page's reloads and the PDF viewer's
/// requests are one read, not a row each.
/// </summary>
public sealed class DocumentActivity(Db db, AuditService audit, AccessService access, DocAccess docAccess)
{
    public static readonly TimeSpan ReadWindow = TimeSpan.FromMinutes(10);

    /// <summary>The extracted text was read (GET content).</summary>
    public const string Viewed = "documents.viewed";
    /// <summary>The file was shown in the browser (GET preview).</summary>
    public const string Previewed = "documents.previewed";
    /// <summary>A model was given passages of the version for an answer (<see cref="RagService"/>).</summary>
    public const string AiUsed = "documents.ai_used";

    /// <summary>Records a read of version <paramref name="v"/> (<see cref="Viewed"/>, <see cref="Previewed"/>) unless the
    /// person's same read of it is in the log from the last <see cref="ReadWindow"/>.</summary>
    public Task Read(UserContext who, string action, DocumentRow d, LibraryRow lib, VersionRow v, JsonObject? extra = null, CancellationToken ct = default) =>
        db.Tx((_, tx) => ReadOnce(tx, who, action, d.Id, v.Id, lib.WorkspaceId, Details(d.Name, v.Label, v.Id, extra), ct), ct);

    /// <summary>The versions whose passages a model was given for an answer, each recorded once per person and
    /// <see cref="ReadWindow"/>, in the transaction that stores the answer.</summary>
    public async Task UsedByAi(NpgsqlTransaction tx, UserContext who, IEnumerable<Passage> passages, Guid conversationId, Guid messageId, CancellationToken ct = default)
    {
        // in id order, so two answers for one person take the versions' locks in the same order
        var versions = passages.GroupBy(p => p.VersionId).Select(g => g.First()).OrderBy(p => p.VersionId).ToList();
        if (versions.Count == 0) return;
        var workspaces = (await tx.Connection!.QueryAsync<(Guid Id, Guid Workspace)>(tx.Cmd("select id, workspace_id from docs.libraries where id = any(@ids)",
            new { ids = versions.Select(p => p.LibraryId).Distinct().ToArray() }, ct))).ToDictionary(x => x.Id, x => x.Workspace);
        foreach (var p in versions)
            await ReadOnce(tx, who, AiUsed, p.DocumentId, p.VersionId, workspaces.TryGetValue(p.LibraryId, out var ws) ? ws : null,
                Details(p.DocumentName, p.VersionLabel, p.VersionId, new JsonObject { ["conversation"] = conversationId.ToString(), ["message"] = messageId.ToString() }), ct);
    }

    private async Task ReadOnce(NpgsqlTransaction tx, UserContext who, string action, Guid documentId, Guid versionId, Guid? workspaceId, JsonObject details, CancellationToken ct)
    {
        if (who.User?.Id is { } actor)
        {
            var c = tx.Connection!;
            // one at a time per person, read and version: two requests at once must not both find no row
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@key, 0))", new { key = $"{action}:{actor}:{versionId}" }, ct));
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                    select exists (select 1 from core.audit_log
                                   where object_type = 'document' and object_id = @id and action = @action and actor_id = @actor
                                     and details->>'versionId' = @vid and at > now() - @window)
                    """, new { id = documentId.ToString(), action, actor, vid = versionId.ToString(), window = ReadWindow }, ct)))
                return;
        }
        await audit.Write(who, action, "document", documentId.ToString(), details, workspaceId, tx, ct);
    }

    private static JsonObject Details(string name, string? version, Guid versionId, JsonObject? extra)
    {
        var o = new JsonObject { ["name"] = name, ["version"] = version, ["versionId"] = versionId.ToString() };
        foreach (var (k, v) in extra ?? []) o[k] = v?.DeepClone();
        return o;
    }

    /// <summary>A row of the activity: when, who, what, on which version, with the comment people gave and the parts of
    /// the document a change touched (names of columns, never their values; no address or browser).</summary>
    public sealed record Row(long Id, DateTime At, Guid? ActorId, string? ActorName, string Action, string? Version, string? Comment, List<string>? Changed);

    /// <summary>
    /// The activity of a document the person sees (<paramref name="d"/> was loaded for them), newest first, for holders of
    /// «مشاهدهٔ ممیزی مورد» on it and of «مشاهدهٔ رویدادنگار»: the rows of the document and of its own permissions.
    /// </summary>
    public async Task<Paged<Row>> List(UserContext who, DocumentRow d, LibraryRow lib, PageQuery page, CancellationToken ct = default)
    {
        if (!await docAccess.Allows(who, d, lib, Perm.ViewAudit, ct) && !(await access.Global(who, ct)).Has(Perm.ViewAuditLog))
            throw ApiException.Forbidden("دیدن فعالیت این سند دسترسی «مشاهدهٔ ممیزی مورد» می‌خواهد.");
        var ids = d.SecurableId is { } s ? new[] { d.Id.ToString(), s.ToString() } : [d.Id.ToString()];
        const string where = "object_type = 'document' and object_id = any(@ids)";
        var total = await db.Scalar<long>($"select count(*) from core.audit_log where {where}", new { ids }, ct);
        var rows = await db.Query<(long Id, DateTime At, Guid? ActorId, string? ActorName, string Action, JsonObject? Details)>($"""
            select id, at, actor_id, actor_name, action, details from core.audit_log where {where}
            order by at desc, id desc limit @size offset @offset
            """, new { ids, size = page.SafeSize, offset = page.Offset }, ct);
        var columns = lib.Parsed.Columns;
        return new Paged<Row>(rows.Select(r => new Row(r.Id, r.At, r.ActorId, r.ActorName, r.Action, Text(r.Details?["version"]), Text(r.Details?["comment"]),
            r.Action == "documents.updated" ? Changed(r.Details, columns) : null)).ToList(), total, page.SafePage, page.SafeSize);
    }

    private static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>What a change of the document's fields touched (documents.updated: the new values and «previous»): its
    /// name, title, tags and the labels of the columns whose values differ.</summary>
    internal static List<string> Changed(JsonObject? details, IReadOnlyList<ColumnDef> columns)
    {
        var changed = new List<string>();
        if (details is null) return changed;
        var previous = details["previous"] as JsonObject;
        if (Text(details["name"]) is { } name && name != Text(previous?["name"])) changed.Add("نام");
        // the title is in the change when it was given («» clears it)
        if (details.ContainsKey("title") && details["title"] is not null && Text(details["title"])?.Trim() != Text(previous?["title"])) changed.Add("عنوان");
        if (details["tags"] is JsonArray tags && !JsonNode.DeepEquals(tags, previous?["tags"] ?? new JsonArray())) changed.Add("برچسب‌ها");
        if (details["metadata"] is JsonObject metadata)
        {
            var before = previous?["metadata"] as JsonObject;
            foreach (var key in metadata.Select(p => p.Key).Union(before?.Select(p => p.Key) ?? []))
                if (!JsonNode.DeepEquals(metadata[key], before?[key]))
                    changed.Add(columns.FirstOrDefault(c => c.Key == key)?.Label is { Length: > 0 } label ? label : key);
        }
        return changed;
    }
}
