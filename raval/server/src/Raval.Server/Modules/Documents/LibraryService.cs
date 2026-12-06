using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Workspaces;
using Raval.Core.Persian;
using Raval.Core.Storage;

namespace Raval.Modules.Documents;

public sealed record LibraryInput(Guid WorkspaceId, string Key, string Name, string? Description, JsonObject? Settings);
public sealed record LibraryUpdate(string? Name, string? Description, JsonObject? Settings);
public sealed record FolderInput(Guid? ParentId, string Name);
public sealed record FolderUpdate(string? Name, Guid? ParentId, bool MoveToRoot = false);
/// <summary>A recycle-bin entry: «document», «folder» (a deleted tree) or, in the workspace's bin, «library».</summary>
public sealed record RecycleItem(string Type, Guid Id);
public sealed record RecycleRequest(List<RecycleItem> Items);

/// <summary>Libraries (securable under the workspace), folders (tree with materialised paths, optional unique
/// permissions), securables on demand for folders and documents, and the recycle bin in two stages: a library's own
/// bin, and the workspace's bin for its administrators with what the libraries' bins emptied and the deleted libraries.</summary>
public sealed partial class LibraryService(Db db, AccessService access, Securables securables, DocAccess docAccess, AuditService audit,
    BlobStore blobs, JobQueue queue, AiGovernance governance)
{
    public static readonly string[] AllowedColumnTypes =
    [
        "text", "textarea", "number", "currency", "percent", "email", "mobile", "phone", "nationalCode", "legalId", "sheba", "card",
        "postalCode", "date", "datetime", "time", "select", "multiselect", "radio", "checkbox", "checkboxes", "switch", "rating",
        "user", "users", "group", "orgUnit",
    ];

    private static readonly HashSet<string> ReservedKeys =
        ["name", "title", "tags", "status", "createdBy", "createdAt", "updatedBy", "updatedAt", "contentType", "extension", "size", "folderId", "id"];

    [GeneratedRegex("^[a-z][a-z0-9_-]{1,40}$")] private static partial Regex KeyRegex();
    [GeneratedRegex("^[a-zA-Z][a-zA-Z0-9_]{0,40}$")] private static partial Regex ColumnKeyRegex();

    public async Task<LibraryRow> Library(Guid id, CancellationToken ct = default) =>
        await db.One<LibraryRow>("select * from docs.libraries where id = @id and deleted_at is null", new { id }, ct) ?? throw ApiException.NotFound("کتابخانه پیدا نشد.");

    public async Task<FolderRow> Folder(Guid id, Guid libraryId, CancellationToken ct = default) =>
        await db.One<FolderRow>("select * from docs.folders where id = @id and library_id = @libraryId and deleted_at is null", new { id, libraryId }, ct)
        ?? throw ApiException.NotFound("پوشه پیدا نشد.");

    /// <summary>
    /// First inside every transaction that writes into a library — its settings, folders, documents, versions, locks,
    /// approvals, recycle bin: the library's workspace is not archived (an archived workspace is frozen with its
    /// libraries, <see cref="WorkspaceGuard"/>: 409 workspace_archived; the workspace row stays key-share locked until the
    /// commit, so an archive waits for the write). Permissions and re-indexing stay open.
    /// </summary>
    internal static Task RequireWritable(NpgsqlTransaction tx, LibraryRow lib, CancellationToken ct) => WorkspaceGuard.RequireWritable(tx, lib.WorkspaceId, ct);

    /// <summary>The same refusal at once, outside a transaction: before an upload's body is read, or for work queued
    /// rather than written here (a summary).</summary>
    internal async Task RequireWritableNow(LibraryRow lib, CancellationToken ct)
    {
        if (await WorkspaceGuard.ArchivedName(db, lib.WorkspaceId, ct) is { } name) throw WorkspaceGuard.Refusal(name);
    }

    // ------------------------------------------------------------------------------------------ libraries

    public static LibrarySettings ValidateSettings(JsonObject? json, LibrarySettings? current = null)
    {
        LibrarySettings s;
        if (json is null) s = current ?? new LibrarySettings();
        else
        {
            // a value of the wrong type is refused (it never resets the library's settings to the defaults)
            try { s = json.Deserialize<LibrarySettings>(Json.Options) ?? new LibrarySettings(); }
            catch (JsonException e)
            {
                var field = (e.Path ?? "").TrimStart('$', '.');
                throw ApiException.Validation(new Dictionary<string, string[]> { [field.Length > 0 ? field : "settings"] = ["تنظیمات کتابخانه معتبر نیست."] });
            }
        }
        var errors = new Dictionary<string, string[]>();
        if (s.Versioning is not ("none" or "major" or "major_minor")) errors["versioning"] = ["نسخه‌بندی باید «بدون نسخه»، «اصلی» یا «اصلی و فرعی» باشد."];
        if (s.MaxVersions is < 0 or > 1000) errors["maxVersions"] = ["تعداد نسخه‌های نگه‌داشته باید بین ۰ تا ۱۰۰۰ باشد."];
        var keys = new HashSet<string>();
        for (var i = 0; i < s.Columns.Count; i++)
        {
            var c = s.Columns[i];
            c.Key = (c.Key ?? "").Trim();
            c.Label = (c.Label ?? "").Trim();
            var field = $"columns[{i}]";
            if (!ColumnKeyRegex().IsMatch(c.Key) || ReservedKeys.Contains(c.Key)) errors[field + ".key"] = [$"کلید ستون «{c.Key}» معتبر نیست (حرف لاتین، عدد و _؛ نام‌های رزروشده مجاز نیست)."];
            else if (!keys.Add(c.Key)) errors[field + ".key"] = [$"کلید ستون «{c.Key}» تکراری است."];
            if (c.Label.Length == 0) errors[field + ".label"] = ["عنوان ستون لازم است."];
            c.Help = string.IsNullOrWhiteSpace(c.Help) ? null : c.Help.Trim();
            if (c.Help is { Length: > 500 }) errors[field + ".help"] = ["راهنمای ستون حداکثر ۵۰۰ نویسه است."];
            var typed = AllowedColumnTypes.Contains(c.Type);
            if (!typed) errors[field + ".type"] = [$"نوع «{c.Type}» برای ستون کتابخانه مجاز نیست."];
            if (c.Type is "select" or "multiselect" or "radio" or "checkboxes")
            {
                c.Options = (c.Options ?? []).Where(o => !string.IsNullOrWhiteSpace(o.Value)).ToList();
                foreach (var o in c.Options) if (string.IsNullOrWhiteSpace(o.Label)) o.Label = o.Value;
                if (c.Options.Count == 0) errors[field + ".options"] = ["گزینه‌های ستون را وارد کنید."];
            }
            else c.Options = null;
            // a default is kept as a value of the column (what an upload would store), so it is checked like one
            if (ConditionEvaluator.IsBlank(c.Default)) c.Default = null;
            else if (typed && !errors.ContainsKey(field + ".options"))
            {
                var (value, error) = DocumentService.Coerce(c, c.Default!);
                if (error is not null) errors[field + ".default"] = [$"مقدار پیش‌فرض «{c.Label}»: {error}"];
                else c.Default = value;
            }
        }
        s.AllowedExtensions = s.AllowedExtensions.Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length > 0)
            .Select(e => e.StartsWith('.') ? e : "." + e).Distinct().ToList();
        // AI governance: confidential and secret libraries never reach a model; summaries are AI
        s.Sensitivity = (s.Sensitivity ?? "").Trim();
        s.AiExcluded ??= [];
        if (!AiGovernance.Sensitivities.Contains(s.Sensitivity)) errors["sensitivity"] = ["طبقه‌بندی باید «عمومی»، «داخلی»، «محرمانه» یا «سری» باشد."];
        else if (s.Closed && s.AiEnabled) errors["aiEnabled"] = ["هوش مصنوعی برای کتابخانهٔ محرمانه یا سری روشن نمی‌شود."];
        if (s.AutoSummary && !s.AiOpen && !errors.ContainsKey("aiEnabled")) errors["autoSummary"] = ["خلاصهٔ خودکار به روشن بودن هوش مصنوعی کتابخانه نیاز دارد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return s;
    }

    private static void ValidateName(string? name, string? key)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 150) errors["name"] = ["نام کتابخانه لازم است (حداکثر ۱۵۰ نویسه)."];
        if (key is not null && !KeyRegex().IsMatch(key)) errors["key"] = ["کلید باید با حرف لاتین کوچک شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    public async Task<Guid> CreateLibrary(UserContext who, LibraryInput input, CancellationToken ct = default)
    {
        var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @id", new { id = input.WorkspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.ManageLists, ct, "برای ساخت کتابخانه دسترسی «طراحی فرم و فهرست» در این فضای کاری لازم است.");
        ValidateName(input.Name, input.Key);
        var settings = ValidateSettings(input.Settings);
        await governance.Resolve(settings, null, ct);
        // the AI on, a classification or exclusions from the start: decided by those who manage the workspace's permissions
        if (AiGovernance.Chosen(settings)) await access.Demand(who, ws.SecurableId, Perm.ManagePermissions, ct, AiGovernance.NeedsManagePermissions);
        if (await db.Scalar<bool>("select exists(select 1 from docs.libraries where key = @key and deleted_at is null)", new { key = input.Key }, ct))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["key"] = ["این کلید پیش‌تر استفاده شده است."] });
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, ws.Id, ct);
            var sid = await securables.Create(tx, "library", ws.SecurableId, input.Name.Trim(), who.User?.Id, ws.Id, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into docs.libraries (id, workspace_id, securable_id, key, name, description, settings, created_by)
                values (@id, @ws, @sid, @key, @name, @description, @settings, @by)
                """, new { id, ws = ws.Id, sid, key = input.Key, name = input.Name.Trim(), description = input.Description?.Trim(), settings = new Jsonb(settings.ToJson()), by = who.User?.Id }, ct));
            await audit.Write(who, "documents.library_created", "library", id.ToString(), new { input.Key, input.Name, settings = settings.ToJson() }, ws.Id, tx, ct);
            await governance.Record(who, audit, new LibraryRow { Id = id, WorkspaceId = ws.Id, SecurableId = sid, Name = input.Name.Trim() }, null, settings, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task UpdateLibrary(UserContext who, Guid id, LibraryUpdate input, CancellationToken ct = default)
    {
        var lib = await Library(id, ct);
        await access.Demand(who, lib.SecurableId, Perm.ManageLists, ct);
        if (input.Name is not null) ValidateName(input.Name, null);
        var settings = ValidateSettings(AiGovernance.KeepUnsent(input.Settings, lib.Parsed), lib.Parsed);
        await governance.Resolve(settings, lib.Parsed, ct);
        if (AiGovernance.Changed(lib.Parsed, settings)) await access.Demand(who, lib.SecurableId, Perm.ManagePermissions, ct, AiGovernance.NeedsManagePermissions);
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.libraries set name = coalesce(@name, name), description = coalesce(@description, description), settings = @settings where id = @id",
                new { id, name = input.Name?.Trim(), description = input.Description, settings = new Jsonb(settings.ToJson()) }, ct));
            if (input.Name is not null) await securables.Rename(tx, lib.SecurableId, input.Name.Trim(), ct);
            await audit.Write(who, "documents.library_updated", "library", id.ToString(), new { input.Name, settings = settings.ToJson() }, lib.WorkspaceId, tx, ct);
            await governance.Record(who, audit, lib, lib.Parsed, settings, tx, ct);
            // the AI just turned on: what is already there is embedded for semantic search (the sweep queues what has no
            // vectors, now rather than at its next run)
            if (settings.AiOpen && !lib.Parsed.AiOpen)
                await queue.Enqueue(Lanes.Ingest, EmbedSweepJob.KindName, new { libraryId = id },
                    new EnqueueOptions(0, OwnerId: who.User?.Id, DedupeKey: EmbedSweepJob.KindName + ":opened"), tx, ct);
            // summaries just switched on: summarise what is already there (in the background)
            if (settings.AutoSummary && !lib.Parsed.AutoSummary)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.jobs (id, lane, kind, payload, priority, owner_id, dedupe_key)
                    select gen_random_uuid(), 'ai', 'docs.summarize', jsonb_build_object('documentId', d.id), -5, @by, 'docs.summarize:' || d.id
                    from docs.documents d where d.library_id = @id and d.deleted_at is null and d.summary is null
                    on conflict (dedupe_key) where dedupe_key is not null and status in ('queued','running') do nothing
                    """, new { id, by = who.User?.Id }, ct));
        }, ct);
    }

    /// <summary>
    /// Deletes a library: only its workspace's administrators («مدیریت فضای کاری»; «ویرایش» designs its columns but never
    /// deletes it), who type its name to confirm. It waits in the workspace's recycle bin (<see cref="WorkspaceBin"/>)
    /// until they restore it or delete it for good, or the retention period ends.
    /// </summary>
    public async Task DeleteLibrary(UserContext who, Guid id, string? confirm, CancellationToken ct = default)
    {
        var lib = await Library(id, ct);
        await access.Demand(who, lib.SecurableId, Perm.ManageWorkspace, ct, "حذف کتابخانه دسترسی «مدیریت فضای کاری» لازم دارد.");
        await RequireWritableNow(lib, ct); // an archived workspace's library is not deleted, whatever name is typed
        if (PersianText.Normalize((confirm ?? "").Trim()) != PersianText.Normalize(lib.Name.Trim()))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["confirm"] = [$"برای حذف، نام کتابخانه («{lib.Name}») را بنویسید."] },
                "نام کتابخانه درست نوشته نشده است.");
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            if (await c.ExecuteAsync(tx.Cmd("update docs.libraries set deleted_at = now(), deleted_by = @by where id = @id and deleted_at is null", new { id, by = who.User?.Id }, ct)) == 0)
                throw ApiException.NotFound("کتابخانه پیدا نشد.");
            await audit.Write(who, "documents.library_deleted", "library", id.ToString(), new { lib.Key, lib.Name }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>The access review shown before a library's AI is turned on (holders of «مدیریت دسترسی» on it).</summary>
    public async Task<AiReview> AiReview(UserContext who, Guid id, CancellationToken ct = default)
    {
        who.Require();
        var lib = await Library(id, ct);
        var p = await access.Effective(who, lib.SecurableId, ct);
        if (!p.Has(Perm.ManagePermissions))
            throw p.Has(Perm.BrowseStructure) || p.Has(Perm.ViewItems)
                ? ApiException.Forbidden("بازبینی دسترسی‌ها پیش از روشن کردن هوش مصنوعی دسترسی «مدیریت دسترسی» می‌خواهد.")
                : ApiException.NotFound("کتابخانه پیدا نشد.");
        return await governance.Review(lib, ct);
    }

    /// <summary>
    /// Re-indexes every visible version of the library as bulk work (off-peak or idle): one job, a person's request refused
    /// past their backlog like an upload, feeds the versions into the ingest lane as its bulk backlog has room
    /// (<see cref="LibraryReindexJob"/>) — the same library's reindex under way is the one. Returns how many versions it covers.
    /// </summary>
    public async Task<int> Reindex(UserContext who, Guid id, CancellationToken ct = default)
    {
        var lib = await Library(id, ct);
        await access.Demand(who, lib.SecurableId, Perm.ManageLists, ct);
        return await db.Tx(async (c, tx) =>
        {
            var count = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                select count(*)::int
                from docs.documents d join docs.document_versions v on v.id in (d.current_version_id, d.published_version_id)
                where d.library_id = @id and d.deleted_at is null
                """, new { id }, ct));
            await queue.Enqueue(Lanes.Ingest, LibraryReindexJob.KindName, new JsonObject { ["libraryId"] = id.ToString() },
                new EnqueueOptions(OwnerId: who.User?.Id, DedupeKey: LibraryReindexJob.KindName + ":" + id, Admit: true), tx, ct);
            await audit.Write(who, "documents.library_reindexed", "library", id.ToString(), new { count }, lib.WorkspaceId, tx, ct);
            return count;
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ folders

    public static string CleanName(string? name, string what = "نام")
    {
        var n = Raval.Core.Persian.PersianText.Clean(name);
        foreach (var ch in Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|'])) n = n.Replace(ch, '_');
        n = n.Trim().Trim('.').Trim();
        if (n.Length == 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = [$"{what} لازم است."] });
        if (n.Length > 150) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = [$"{what} حداکثر ۱۵۰ نویسه است."] });
        return n;
    }

    public async Task<Guid> CreateFolder(UserContext who, Guid libraryId, FolderInput input, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        var name = CleanName(input.Name, "نام پوشه");
        FolderRow? parent = input.ParentId is { } pid ? await Folder(pid, libraryId, ct) : null;
        await access.Demand(who, await docAccess.FolderSecurable(parent?.Id, lib, ct), Perm.AddItems, ct, "برای ساخت پوشه در اینجا دسترسی «افزودن» لازم است.");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            await InsertFolder(tx, id, lib, parent, name, who, ct);
            await audit.Write(who, "documents.folder_created", "folder", id.ToString(), new { library = libraryId, parent = parent?.Id, name }, lib.WorkspaceId, tx, ct);
        }, ct);
        return id;
    }

    internal static async Task InsertFolder(NpgsqlTransaction tx, Guid id, LibraryRow lib, FolderRow? parent, string name, UserContext who, CancellationToken ct)
    {
        if (parent is not null) await LockLiveFolder(tx, parent.Id, ct);
        var exists = await tx.Connection!.ExecuteScalarAsync<bool>(tx.Cmd("""
            select exists(select 1 from docs.folders where library_id = @lib and parent_id is not distinct from @parent and lower(name) = lower(@name) and deleted_at is null)
            """, new { lib = lib.Id, parent = parent?.Id, name }, ct));
        if (exists) throw ApiException.Conflict($"پوشه‌ای با نام «{name}» اینجا هست.", "exists");
        await tx.Connection!.ExecuteAsync(tx.Cmd("""
            insert into docs.folders (id, library_id, parent_id, name, path, created_by)
            values (@id, @lib, @parent, @name, @path, @by)
            """, new { id, lib = lib.Id, parent = parent?.Id, name, path = (parent?.Path ?? []).Append(id).ToArray(), by = who.User?.Id }, ct));
    }

    /// <summary>
    /// Inside a transaction that puts something into a folder (upload, move, new folder, restore): the folder is not
    /// deleted, and stays so until the commit — a concurrent delete of the folder waits and then takes the new item
    /// into the recycle bin with the rest, instead of leaving it live inside a deleted folder.
    /// </summary>
    internal static async Task LockLiveFolder(NpgsqlTransaction tx, Guid folderId, CancellationToken ct)
    {
        if (!await LiveFolder(tx, folderId, ct)) throw ApiException.NotFound("پوشه پیدا نشد.");
    }

    /// <summary>Is the folder not deleted? Locks it (for share) until the transaction ends when it is not.</summary>
    internal static async Task<bool> LiveFolder(NpgsqlTransaction tx, Guid folderId, CancellationToken ct) =>
        await tx.Connection!.ExecuteScalarAsync<Guid?>(tx.Cmd("select id from docs.folders where id = @folderId and deleted_at is null for share", new { folderId }, ct)) is not null;

    public async Task UpdateFolder(UserContext who, Guid libraryId, Guid id, FolderUpdate input, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        var folder = await Folder(id, libraryId, ct);
        var sec = await docAccess.FolderSecurable(folder.Id, lib, ct);
        await access.Demand(who, sec, Perm.EditItems, ct, "برای تغییر این پوشه دسترسی «ویرایش» لازم است.");
        var name = input.Name is null ? folder.Name : CleanName(input.Name, "نام پوشه");
        var moving = input.MoveToRoot ? folder.ParentId is not null : input.ParentId is { } np && np != folder.ParentId;
        FolderRow? target = null;
        var into = lib.SecurableId;
        if (moving && !input.MoveToRoot)
        {
            target = await Folder(input.ParentId!.Value, libraryId, ct);
            if (target.Path.Contains(folder.Id)) throw ApiException.BadRequest("پوشه را نمی‌توان به درون خودش منتقل کرد.");
            into = await docAccess.FolderSecurable(target.Id, lib, ct);
            await access.Demand(who, into, Perm.AddItems, ct, "در پوشهٔ مقصد دسترسی «افزودن» ندارید.");
        }
        else if (moving) await access.Demand(who, lib.SecurableId, Perm.AddItems, ct, "در ریشهٔ کتابخانه دسترسی «افزودن» ندارید.");
        var parentId = moving ? target?.Id : folder.ParentId;
        // what has permissions of its own in the folder goes under the new parent's (separation of duties: Securables.Reparenting)
        await securables.Reparenting(who, moving ? await SubtreeSecurables(folder.Id, ct) : [], [into], "documents.folder_moved", async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            if (target is not null) await LockLiveFolder(tx, target.Id, ct);
            var clash = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                select exists(select 1 from docs.folders where library_id = @lib and parent_id is not distinct from @parent and lower(name) = lower(@name) and deleted_at is null and id <> @id)
                """, new { lib = libraryId, parent = parentId, name, id }, ct));
            if (clash) throw ApiException.Conflict($"پوشه‌ای با نام «{name}» در مقصد هست.", "exists");
            await c.ExecuteAsync(tx.Cmd("update docs.folders set name = @name, updated_at = now() where id = @id", new { id, name }, ct));
            if (folder.SecurableId is { } fs && name != folder.Name) await securables.Rename(tx, fs, name, ct);
            if (moving)
            {
                await c.ExecuteAsync(tx.Cmd("update docs.folders set parent_id = @parentId where id = @id", new { id, parentId }, ct));
                await Rebase(tx, lib, folder.Id, target?.Path ?? [], ct);
            }
            await audit.Write(who, moving ? "documents.folder_moved" : "documents.folder_renamed", "folder", id.ToString(),
                new { from = folder.Name, to = name, parent = parentId }, lib.WorkspaceId, tx, ct);
        }, ct);
        if (moving) access.InvalidateSecurables();
    }

    /// <summary>The securables of a folder's subtree (its folders' and documents' with permissions of their own, deleted ones
    /// too, as <see cref="Rebase"/> moves them).</summary>
    private async Task<List<Guid>> SubtreeSecurables(Guid folderId, CancellationToken ct) => [.. await db.Query<Guid>("""
        select securable_id from docs.folders where @folderId = any(path) and securable_id is not null
        union
        select d.securable_id from docs.documents d join docs.folders f on f.id = d.folder_id where @folderId = any(f.path) and d.securable_id is not null
        """, new { folderId }, ct)];

    /// <summary>After a folder moved (or was restored elsewhere): paths of its subtree, the parents of securables in it
    /// (inheriting ones take their new parent's ACL) and the permission scope of its documents.</summary>
    internal static async Task Rebase(NpgsqlTransaction tx, LibraryRow lib, Guid folderId, Guid[] newParentPath, CancellationToken ct)
    {
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("""
            update docs.folders set path = @prefix || path[array_position(path, @folderId):array_length(path, 1)]
            where @folderId = any(path)
            """, new { folderId, prefix = newParentPath }, ct));
        // securables of folders in the subtree, top-down: parent = nearest securable above
        var subtree = (await c.QueryAsync<(Guid Id, Guid? ParentId, Guid? SecurableId, int Depth)>(tx.Cmd("""
            select id, parent_id, securable_id, array_length(path, 1) as depth from docs.folders where @folderId = any(path) order by depth
            """, new { folderId }, ct))).ToList();
        foreach (var f in subtree.Where(f => f.SecurableId is not null))
        {
            var parentSec = f.ParentId is null ? lib.SecurableId
                : await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select docs.folder_scope(@p)", new { p = f.ParentId }, ct)) ?? lib.SecurableId;
            await Reparent(tx, f.SecurableId!.Value, parentSec, ct);
        }
        var ids = subtree.Select(f => f.Id).ToArray();
        // documents with their own securable hang under their folder's scope; the others take it as their scope
        var docs = (await c.QueryAsync<(Guid Id, Guid? FolderId, Guid SecurableId)>(tx.Cmd(
            "select id, folder_id, securable_id from docs.documents where folder_id = any(@ids) and securable_id is not null", new { ids }, ct))).ToList();
        foreach (var d in docs)
        {
            var parentSec = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select docs.folder_scope(@f)", new { f = d.FolderId }, ct)) ?? lib.SecurableId;
            await Reparent(tx, d.SecurableId, parentSec, ct);
        }
        await c.ExecuteAsync(tx.Cmd("update docs.documents set scope_securable_id = docs.folder_scope(folder_id) where folder_id = any(@ids) and securable_id is null",
            new { ids }, ct));
    }

    /// <summary>Moves a securable under a new parent; while it inherits, it (and its inheriting subtree) takes the parent's ACL.</summary>
    internal static async Task Reparent(NpgsqlTransaction tx, Guid securableId, Guid parentId, CancellationToken ct)
    {
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("update iam.securables set parent_id = @parentId where id = @securableId", new { securableId, parentId }, ct));
        var inherits = await c.ExecuteScalarAsync<bool>(tx.Cmd("select inherits from iam.securables where id = @securableId", new { securableId }, ct));
        if (!inherits) return;
        await c.ExecuteAsync(tx.Cmd("""
            with recursive sub(id) as (
              select @securableId::uuid
              union all
              select s.id from iam.securables s join sub on s.parent_id = sub.id where s.inherits)
            update iam.securables set acl_id = (select acl_id from iam.securables where id = @parentId) where id in (select id from sub)
            """, new { securableId, parentId }, ct));
    }

    /// <summary>The folder's own securable (created inheriting from its scope on first use), for unique permissions:
    /// for people who may manage or share the folder; a folder the person cannot see is not found.</summary>
    public async Task<Guid> EnsureFolderSecurable(UserContext who, Guid libraryId, Guid id, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        var folder = await Folder(id, libraryId, ct);
        var scope = await db.Scalar<Guid?>("select docs.folder_scope(@id)", new { id }, ct);
        if (!await (await FolderReader(who, lib, ct))(scope)) throw ApiException.NotFound("پوشه پیدا نشد.");
        var mine = await access.Effective(who, scope ?? lib.SecurableId, ct);
        if (!mine.Has(Perm.ManagePermissions) && !mine.Has(Perm.ShareItems)) throw ApiException.Forbidden("برای تعیین دسترسی این پوشه دسترسی «مدیریت دسترسی» لازم است.");
        if (folder.SecurableId is { } existing) return existing;
        var parentSec = await docAccess.FolderSecurable(folder.ParentId, lib, ct);
        var sid = await db.Tx(async (c, tx) =>
        {
            var current = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select securable_id from docs.folders where id = @id for update", new { id }, ct));
            if (current is { } already) return already;
            var s = await securables.Create(tx, "folder", parentSec, folder.Name, who.User?.Id, lib.WorkspaceId, ct: ct);
            await AiGovernance.Label(tx, s, lib, ct);
            await c.ExecuteAsync(tx.Cmd("update docs.folders set securable_id = @s where id = @id", new { s, id }, ct));
            // securables below the folder now hang under it (same ACL while everything inherits)
            await c.ExecuteAsync(tx.Cmd("""
                update iam.securables set parent_id = @s
                where parent_id = @parentSec and id <> @s and id in (
                  select securable_id from docs.folders where @id = any(path) and id <> @id and securable_id is not null
                  union all
                  select d.securable_id from docs.documents d join docs.folders f on f.id = d.folder_id where @id = any(f.path) and d.securable_id is not null)
                """, new { s, parentSec, id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set scope_securable_id = docs.folder_scope(folder_id)
                where securable_id is null and folder_id in (select id from docs.folders where @id = any(path))
                """, new { id }, ct));
            await audit.Write(who, "documents.folder_securable", "folder", id.ToString(), new { securable = s, folder.Name }, lib.WorkspaceId, tx, ct);
            return s;
        }, ct);
        access.InvalidateSecurables();
        return sid;
    }

    /// <summary>The folder tree a person may see: folders they can read, plus the ancestors of anything visible inside.</summary>
    public async Task<List<JsonObject>> FolderTree(UserContext who, LibraryRow lib, CancellationToken ct = default)
    {
        var folders = (await db.Query<FolderRow>("select * from docs.folders where library_id = @id and deleted_at is null order by name", new { id = lib.Id }, ct)).ToList();
        if (folders.Count == 0) return [];
        var byId = folders.ToDictionary(f => f.Id);
        var reads = await FolderReader(who, lib, ct);
        var visible = new HashSet<Guid>();
        foreach (var f in folders)
        {
            Guid? sec = null;
            for (var i = f.Path.Length - 1; i >= 0 && sec is null; i--)
                if (byId.TryGetValue(f.Path[i], out var a) && a.SecurableId is not null) sec = a.SecurableId;
            if (await reads(sec)) visible.Add(f.Id);
        }
        // folders holding documents the person can see through unique permissions
        var scope = await docAccess.Scope(who, [lib], ct: ct);
        var holding = await db.Query<Guid>($"select distinct d.folder_id from docs.documents d {scope.Joins} where d.library_id = @lib and d.folder_id is not null and {scope.Where}",
            scope.Args(new { lib = lib.Id }), ct);
        foreach (var fid in holding)
            if (byId.TryGetValue(fid, out var f)) foreach (var a in f.Path) visible.Add(a);
        foreach (var f in folders.Where(f => visible.Contains(f.Id)).ToList())
            foreach (var a in f.Path) visible.Add(a);
        var result = new List<JsonObject>();
        foreach (var f in folders.Where(f => visible.Contains(f.Id)))
        {
            var unique = f.SecurableId is { } s && await access.Securable(s, ct) is { Inherits: false };
            result.Add(new JsonObject { ["id"] = f.Id, ["parentId"] = f.ParentId, ["name"] = f.Name, ["securableId"] = f.SecurableId, ["unique"] = unique });
        }
        return result;
    }

    /// <summary>Whether a person may see a folder whose scope (its nearest securable; null = the library's) is given:
    /// «مشاهده» or «مرور ساختار» on that scope, or read rights on the library. The folder tree and the recycle bin
    /// use the same test.</summary>
    private async Task<Func<Guid?, Task<bool>>> FolderReader(UserContext who, LibraryRow lib, CancellationToken ct)
    {
        var bypass = await docAccess.Bypass(who, ct);
        var libRead = bypass || (await access.Rows(who, lib.SecurableId, Perm.ViewItems, ct)).Allowed;
        var cache = new Dictionary<Guid, bool>();
        return async sec =>
        {
            if (bypass) return true;
            if (sec is null) return libRead;
            if (!cache.TryGetValue(sec.Value, out var ok))
                cache[sec.Value] = ok = await access.Has(who, sec.Value, Perm.ViewItems, ct) || await access.Has(who, sec.Value, Perm.BrowseStructure, ct);
            return ok;
        };
    }

    // ------------------------------------------------------------------------------------------ delete, recycle bin

    public async Task DeleteFolder(UserContext who, Guid libraryId, Guid id, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        var folder = await Folder(id, libraryId, ct);
        var folderSecurables = (await db.Query<Guid>("""
            select securable_id from docs.folders where @id = any(path) and deleted_at is null and securable_id is not null
            """, new { id }, ct)).ToList();
        var docs = (await db.Query<DocumentRow>("""
            select d.* from docs.documents d join docs.folders f on f.id = d.folder_id where @id = any(f.path) and d.deleted_at is null
            """, new { id }, ct)).ToList();
        await DemandDeleteTree(who, lib, folder, folderSecurables, docs, ct);
        var locked = await db.Scalar<string?>("""
            select u.display_name from docs.documents d join docs.folders f on f.id = d.folder_id join iam.users u on u.id = d.checked_out_by
            where @id = any(f.path) and d.deleted_at is null and d.checked_out_by is not null and d.checked_out_by <> @me limit 1
            """, new { id, me = who.User?.Id ?? Guid.Empty }, ct);
        if (locked is not null) throw ApiException.Conflict($"سندی در این پوشه در اختیار «{locked}» است.", "checked_out");
        var batch = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            // a deleted item starts in the library's bin (the first stage)
            await c.ExecuteAsync(tx.Cmd("""
                update docs.folders set deleted_at = now(), deleted_by = @by, delete_batch = @batch, purged_at = null, purged_by = null
                where @id = any(path) and deleted_at is null
                """, new { id, by = who.User?.Id, batch }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set deleted_at = now(), deleted_by = @by, delete_batch = @batch, purged_at = null, purged_by = null
                where deleted_at is null and folder_id in (select f.id from docs.folders f where @id = any(f.path))
                """, new { id, by = who.User?.Id, batch }, ct));
            await audit.Write(who, "documents.folder_deleted", "folder", id.ToString(), new { folder.Name, batch }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>
    /// Deleting or purging a folder tree needs «حذف» on the folder's scope, on every folder inside that has its own
    /// securable, and on every document inside — read with the row filters of the granting assignments, so a right
    /// limited to some documents never takes the others with the folder.
    /// </summary>
    private async Task DemandDeleteTree(UserContext who, LibraryRow lib, FolderRow root, IReadOnlyCollection<Guid> folderSecurables, IReadOnlyCollection<DocumentRow> docs,
        CancellationToken ct)
    {
        await access.Demand(who, await docAccess.FolderSecurable(root.Id, lib, ct), Perm.DeleteItems, ct, "برای حذف این پوشه دسترسی «حذف» لازم است.");
        foreach (var s in folderSecurables.Distinct())
            if (!await access.Has(who, s, Perm.DeleteItems, ct)) throw ApiException.Forbidden("برخی موارد درون این پوشه را نمی‌توانید حذف کنید.");
        // a filtered «حذف» decides on each document itself, a newer draft included (DocAccess.OnVersionRead)
        foreach (var d in docs)
            if (!await docAccess.Allows(who, d, lib, Perm.DeleteItems, ct)) throw ApiException.Forbidden("برخی موارد درون این پوشه را نمی‌توانید حذف کنید.");
    }

    /// <summary>Recycle-bin entries of a library: deleted documents (not inside a deleted folder) and deleted folder
    /// trees, those the person deleted or may delete — trimmed like the live library: a folder only when its scope
    /// may be seen (as in the folder tree), with the count of the documents inside that the person may read. What the
    /// bin emptied is in the workspace's bin (<see cref="WorkspaceBin"/>).</summary>
    public Task<List<JsonObject>> RecycleBin(UserContext who, LibraryRow lib, CancellationToken ct = default) => Bin(who, lib, second: false, ct);

    /// <summary>The entries of one stage of a library's recycle bin; the second stage (what its bin emptied) lists every
    /// entry, for the workspace's administrators, trimmed to what the person may read as the first stage is.</summary>
    private async Task<List<JsonObject>> Bin(UserContext who, LibraryRow lib, bool second, CancellationToken ct)
    {
        var scope = await docAccess.Scope(who, [lib], ct: ct);
        var all = second || scope.Bypass || await access.Has(who, lib.SecurableId, Perm.DeleteItems, ct);
        // the size of the version the person read (a reader of the published version is not told a newer draft's)
        var docs = await db.Rows($"""
            select 'document' as type, d.id, d.name, d.folder_id as parent_id, d.deleted_at, d.deleted_by, u.display_name as deleted_by_name,
                   d.purged_at, p.display_name as purged_by_name, {DocAccess.ReadField("size", lib.Parsed)!.Value.Sql} as size
            from docs.documents d {scope.Joins} left join iam.users u on u.id = d.deleted_by left join iam.users p on p.id = d.purged_by
            where d.library_id = @lib and d.deleted_at is not null and (d.purged_at is not null) = @second and vis.vid is not null and {scope.AccessSql}
              and (d.deleted_by = @me or @all)
              and not exists (select 1 from docs.folders f where f.delete_batch = d.delete_batch)
            order by d.deleted_at desc limit 500
            """, scope.Args(new { lib = lib.Id, me = who.User?.Id ?? Guid.Empty, all, second }), ct);
        var folders = await db.Rows($"""
            select 'folder' as type, f.id, f.name, f.parent_id, f.deleted_at, f.deleted_by, u.display_name as deleted_by_name,
                   f.purged_at, p.display_name as purged_by_name, docs.folder_scope(f.id) as scope_securable_id,
                   (select count(*) from docs.documents d {scope.Joins}
                    where d.delete_batch = f.delete_batch and vis.vid is not null and {scope.AccessSql}) as documents
            from docs.folders f left join iam.users u on u.id = f.deleted_by left join iam.users p on p.id = f.purged_by
            where f.library_id = @lib and f.deleted_at is not null and (f.purged_at is not null) = @second and (f.deleted_by = @me or @all)
              and not exists (select 1 from docs.folders pf where pf.id = f.parent_id and pf.delete_batch = f.delete_batch)
            order by f.deleted_at desc limit 200
            """, scope.Args(new { lib = lib.Id, me = who.User?.Id ?? Guid.Empty, all, second }), ct);
        var reads = await FolderReader(who, lib, ct);
        var shown = new List<JsonObject>();
        foreach (var f in folders)
        {
            var sec = f["scopeSecurableId"]?.GetValue<Guid>();
            f.Remove("scopeSecurableId");
            if (await reads(sec)) shown.Add(f);
        }
        return [.. shown, .. docs];
    }

    public async Task Restore(UserContext who, Guid libraryId, RecycleRequest req, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        foreach (var item in req.Items)
        {
            if (item.Type == "folder") await RestoreFolder(who, lib, item.Id, ct);
            else await RestoreDocument(who, lib, item.Id, ct);
        }
        access.InvalidateSecurables();
    }

    private async Task<bool> MayRestore(UserContext who, LibraryRow lib, Guid? deletedBy, Guid securable, CancellationToken ct) =>
        (deletedBy is { } d && d == who.User?.Id) || await access.Has(who, securable, Perm.DeleteItems, ct);

    /// <summary>
    /// An item whose folder is deleted too goes back to the library root — only when that changes nobody's access
    /// (its permissions are its own, or its folders had the library's) and the person may add there; otherwise its
    /// folder has to be restored first, so a restore never widens (or narrows) who reads it.
    /// </summary>
    private async Task DemandRestoreAtRoot(UserContext who, LibraryRow lib, Guid? ownSecurable, Guid? scopeSecurable, CancellationToken ct)
    {
        var unique = ownSecurable is { } own && await access.Securable(own, ct) is { Inherits: false };
        var scopeAcl = (await access.Securable(scopeSecurable ?? lib.SecurableId, ct))?.AclId;
        var libAcl = (await access.Securable(lib.SecurableId, ct))?.AclId;
        if (!unique && scopeAcl != libAcl)
            throw ApiException.Conflict("پوشهٔ این مورد هم حذف شده است و دسترسی‌های آن با ریشهٔ کتابخانه فرق دارد؛ ابتدا پوشه را از سطل بازیافت بازگردانید.", "folder_deleted");
        await access.Demand(who, lib.SecurableId, Perm.AddItems, ct, "پوشهٔ این مورد حذف شده است و در ریشهٔ کتابخانه دسترسی «افزودن» ندارید؛ ابتدا پوشه را بازگردانید.");
    }

    /// <summary>A deleted document that is an entry of one stage of the library's recycle bin and that the person may read
    /// (404 otherwise): not one deleted with its folder, which is restored and emptied with that folder's entry, never by
    /// its own id (as the bin lists it).</summary>
    private async Task<DocumentRow> BinDocument(UserContext who, LibraryRow lib, Guid id, bool second, CancellationToken ct)
    {
        var d = await db.One<DocumentRow>("""
            select d.* from docs.documents d
            where d.id = @id and d.library_id = @lib and d.deleted_at is not null and (d.purged_at is not null) = @second
              and not exists (select 1 from docs.folders f where f.delete_batch = d.delete_batch)
            """, new { id, lib = lib.Id, second }, ct);
        if (d is null || await docAccess.VisibleVersion(who, d.Id, lib, includeDeleted: true, ct) is null) throw ApiException.NotFound("مورد در سطل بازیافت پیدا نشد.");
        return d;
    }

    private async Task RestoreDocument(UserContext who, LibraryRow lib, Guid id, CancellationToken ct)
    {
        var d = await BinDocument(who, lib, id, second: false, ct);
        if (!await MayRestore(who, lib, d.DeletedBy, DocAccess.EffectiveSecurable(d, lib), ct)) throw ApiException.Forbidden();
        // where its folder is gone it comes back at the library's root, under the root's permissions (Securables.Reparenting)
        await securables.Reparenting(who, d.SecurableId is { } own ? [own] : [], [lib.SecurableId], "documents.restored", async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            var folderAlive = d.FolderId is { } f && await LiveFolder(tx, f, ct);
            if (d.FolderId is not null && !folderAlive) await DemandRestoreAtRoot(who, lib, d.SecurableId, d.ScopeSecurableId, ct);
            var folder = folderAlive ? d.FolderId : null;
            var name = await FreeName(tx, lib.Id, folder, d.Name, d.Id, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set deleted_at = null, deleted_by = null, delete_batch = null, purged_at = null, purged_by = null,
                  folder_id = @folder, name = @name, scope_securable_id = case when securable_id is not null then securable_id else docs.folder_scope(@folder) end
                where id = @id
                """, new { id, folder, name }, ct));
            if (d.SecurableId is { } s && folder != d.FolderId)
                await Reparent(tx, s, await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select docs.folder_scope(@folder)", new { folder }, ct)) ?? lib.SecurableId, ct);
            await audit.Write(who, "documents.restored", "document", id.ToString(), new { d.Name, folder }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>A deleted folder the person may see that is an entry of one stage of the recycle bin: the top of its
    /// delete batch (the folders below it are restored and purged with it, never by their own id).</summary>
    private async Task<FolderRow> BinFolder(UserContext who, LibraryRow lib, Guid id, bool second, CancellationToken ct)
    {
        var f = await db.One<FolderRow>("""
            select f.* from docs.folders f
            where f.id = @id and f.library_id = @lib and f.deleted_at is not null and (f.purged_at is not null) = @second
              and not exists (select 1 from docs.folders p where p.id = f.parent_id and p.delete_batch = f.delete_batch)
            """, new { id, lib = lib.Id, second }, ct);
        if (f is null) throw ApiException.NotFound("مورد در سطل بازیافت پیدا نشد.");
        var scope = await db.Scalar<Guid?>("select docs.folder_scope(@id)", new { id = f.Id }, ct);
        if (!await (await FolderReader(who, lib, ct))(scope)) throw ApiException.NotFound("مورد در سطل بازیافت پیدا نشد.");
        return f;
    }

    private async Task RestoreFolder(UserContext who, LibraryRow lib, Guid id, CancellationToken ct)
    {
        var f = await BinFolder(who, lib, id, second: false, ct);
        if (!await MayRestore(who, lib, f.DeletedBy, await docAccess.FolderSecurable(f.Id, lib, ct), ct)) throw ApiException.Forbidden();
        // where its parent is gone it comes back at the library's root, under the root's permissions (Securables.Reparenting)
        await securables.Reparenting(who, await SubtreeSecurables(f.Id, ct), [lib.SecurableId], "documents.folder_restored", async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            var parentAlive = f.ParentId is { } p && await LiveFolder(tx, p, ct);
            if (f.ParentId is not null && !parentAlive)
                await DemandRestoreAtRoot(who, lib, f.SecurableId, await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select docs.folder_scope(@id)", new { id }, ct)), ct);
            var parent = parentAlive ? await c.QueryFirstAsync<FolderRow>(tx.Cmd("select * from docs.folders where id = @p", new { p = f.ParentId }, ct)) : null;
            var name = f.Name;
            for (var i = 2; await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                     select exists(select 1 from docs.folders where library_id = @lib and parent_id is not distinct from @parent and lower(name) = lower(@name) and deleted_at is null)
                     """, new { lib = lib.Id, parent = parent?.Id, name }, ct)); i++)
                name = $"{f.Name} ({DocText.Fa(i)})";
            // what comes back is in no stage of the bin
            await c.ExecuteAsync(tx.Cmd("""
                update docs.folders set deleted_at = null, deleted_by = null, delete_batch = null, purged_at = null, purged_by = null where delete_batch = @b
                """, new { b = f.DeleteBatch }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update docs.documents set deleted_at = null, deleted_by = null, delete_batch = null, purged_at = null, purged_by = null where delete_batch = @b
                """, new { b = f.DeleteBatch }, ct));
            await c.ExecuteAsync(tx.Cmd("update docs.folders set name = @name, parent_id = @parent where id = @id", new { id, name, parent = parent?.Id }, ct));
            if (parent?.Id != f.ParentId) await Rebase(tx, lib, id, parent?.Path ?? [], ct);
            await audit.Write(who, "documents.folder_restored", "folder", id.ToString(), new { f.Name, parent = parent?.Id }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    internal static async Task<string> FreeName(NpgsqlTransaction tx, Guid libraryId, Guid? folderId, string name, Guid? self, CancellationToken ct)
    {
        var c = tx.Connection!;
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        var candidate = name;
        for (var i = 2; await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                 select exists(select 1 from docs.documents where library_id = @libraryId and folder_id is not distinct from @folderId and lower(name) = lower(@candidate)
                   and deleted_at is null and id is distinct from @self)
                 """, new { libraryId, folderId, candidate, self }, ct)); i++)
            candidate = $"{stem} ({DocText.Fa(i)}){ext}";
        return candidate;
    }

    /// <summary>
    /// Empties entries from a library's recycle bin: they move to the second stage, the workspace's bin
    /// (<see cref="WorkspaceBin"/>), where its administrators restore them or delete them for good. A folder entry takes
    /// its whole deleted tree, so it needs «حذف» over everything in it, as deleting it did, and a tree that still holds
    /// something live stays where it is (409, as deleting it for good would).
    /// </summary>
    public async Task Purge(UserContext who, Guid libraryId, RecycleRequest req, CancellationToken ct = default)
    {
        var lib = await Library(libraryId, ct);
        foreach (var item in req.Items)
        {
            if (item.Type == "folder")
            {
                var f = await BinFolder(who, lib, item.Id, second: false, ct);
                await DemandPurgeTree(who, lib, f, ct);
                await db.Tx(async (c, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    await StageBatch(tx, f.DeleteBatch!.Value, who.User?.Id, toSecond: true, ct);
                    await audit.Write(who, "documents.folder_emptied", "folder", f.Id.ToString(), new { f.Name }, lib.WorkspaceId, tx, ct);
                }, ct);
            }
            else
            {
                var d = await BinDocument(who, lib, item.Id, second: false, ct);
                if (!await docAccess.Allows(who, d, lib, Perm.DeleteItems, ct)) throw ApiException.Forbidden();
                await db.Tx(async (c, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    await c.ExecuteAsync(tx.Cmd("update docs.documents set purged_at = now(), purged_by = @by where id = @id and deleted_at is not null and purged_at is null",
                        new { id = d.Id, by = who.User?.Id }, ct));
                    await audit.Write(who, "documents.emptied", "document", d.Id.ToString(), new { d.Name }, lib.WorkspaceId, tx, ct);
                }, ct);
            }
        }
    }

    /// <summary>Purging (or emptying) a deleted folder tree needs «حذف» over everything in it, as deleting it did.</summary>
    private async Task DemandPurgeTree(UserContext who, LibraryRow lib, FolderRow f, CancellationToken ct)
    {
        var (folders, docs) = await BatchContent(f.DeleteBatch!.Value, ct);
        await DemandDeleteTree(who, lib, f, folders.Where(x => x.SecurableId is not null).Select(x => x.SecurableId!.Value).ToList(), docs, ct);
    }

    /// <summary>
    /// Moves a deleted folder tree between the recycle bin's stages: everything deleted under it, as deleting it for good
    /// takes it. A tree that still holds something live (left by an upload that raced the delete) is not emptied.
    /// </summary>
    private static async Task StageBatch(NpgsqlTransaction tx, Guid batch, Guid? by, bool toSecond, CancellationToken ct)
    {
        var c = tx.Connection!;
        var roots = (await c.QueryAsync<Guid>(tx.Cmd("select id from docs.folders where delete_batch = @batch for update", new { batch }, ct))).ToArray();
        if (roots.Length == 0) return;
        if (toSecond) await RefuseLiveInside(tx, roots, ct);
        var folders = (await c.QueryAsync<Guid>(tx.Cmd("select id from docs.folders where path && @roots and deleted_at is not null", new { roots }, ct))).ToArray();
        var args = new { folders, batch, toSecond, by };
        await c.ExecuteAsync(tx.Cmd("""
            update docs.folders set purged_at = case when @toSecond then now() end, purged_by = case when @toSecond then @by end where id = any(@folders)
            """, args, ct));
        await c.ExecuteAsync(tx.Cmd("""
            update docs.documents set purged_at = case when @toSecond then now() end, purged_by = case when @toSecond then @by end
            where (folder_id = any(@folders) or delete_batch = @batch) and deleted_at is not null
            """, args, ct));
    }

    // ------------------------------------------------------------------------------------------ the workspace's recycle bin

    /// <summary>
    /// The workspace's recycle bin, for its administrators («مدیریت فضای کاری» on a library): the deleted libraries, and
    /// what the libraries' own bins emptied (the second stage) — trimmed as a library's bin is, so a folder whose scope
    /// they may not see or a document they may not read is not listed.
    /// </summary>
    public async Task<List<JsonObject>> WorkspaceBin(UserContext who, Guid workspaceId, CancellationToken ct = default)
    {
        who.Require();
        var libs = await db.Query<LibraryRow>("""
            select l.* from docs.libraries l
            where l.workspace_id = @workspaceId and (l.deleted_at is not null
              or exists (select 1 from docs.documents d where d.library_id = l.id and d.purged_at is not null)
              or exists (select 1 from docs.folders f where f.library_id = l.id and f.purged_at is not null))
            order by l.name
            """, new { workspaceId }, ct);
        var result = new List<JsonObject>();
        foreach (var l in libs)
        {
            if (!await access.Has(who, l.SecurableId, Perm.ManageWorkspace, ct)) continue;
            if (l.DeletedAt is not null)
            {
                result.Add((await db.Row("""
                    select 'library' as type, l.id, l.name, l.key, l.deleted_at, l.deleted_by, u.display_name as deleted_by_name,
                           (l.purge_requested_at is not null) as purging,
                           (select count(*) from docs.documents d where d.library_id = l.id) as documents,
                           (select coalesce(sum(d.size), 0) from docs.documents d where d.library_id = l.id) as size
                    from docs.libraries l left join iam.users u on u.id = l.deleted_by where l.id = @id
                    """, new { id = l.Id }, ct))!);
                continue;
            }
            foreach (var e in await Bin(who, l, second: true, ct))
            {
                e["library"] = new JsonObject { ["id"] = l.Id, ["name"] = l.Name };
                result.Add(e);
            }
        }
        return result;
    }

    /// <summary>Restores entries of the workspace's bin: a deleted library comes back (under a free key when its own was
    /// taken meanwhile); what a library's bin emptied goes back to that bin, where its people restore it as before.</summary>
    public async Task WorkspaceRestore(UserContext who, RecycleRequest req, CancellationToken ct = default)
    {
        foreach (var item in req.Items)
        {
            if (item.Type == "library")
            {
                await RestoreLibrary(who, item.Id, ct);
                continue;
            }
            var lib = await AdministeredLibrary(who, item, ct);
            if (item.Type == "folder")
            {
                var f = await BinFolder(who, lib, item.Id, second: true, ct);
                await db.Tx(async (_, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    await StageBatch(tx, f.DeleteBatch!.Value, null, toSecond: false, ct);
                    await audit.Write(who, "documents.folder_unemptied", "folder", f.Id.ToString(), new { f.Name }, lib.WorkspaceId, tx, ct);
                }, ct);
            }
            else
            {
                var d = await BinDocument(who, lib, item.Id, second: true, ct);
                await db.Tx(async (c, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    await c.ExecuteAsync(tx.Cmd("update docs.documents set purged_at = null, purged_by = null where id = @id", new { id = d.Id }, ct));
                    await audit.Write(who, "documents.unemptied", "document", d.Id.ToString(), new { d.Name }, lib.WorkspaceId, tx, ct);
                }, ct);
            }
        }
    }

    /// <summary>
    /// Deletes entries of the workspace's bin for good: documents and folder trees with their versions, chunks, unique
    /// securables and the files nothing else uses (a folder entry needs «حذف» over everything in it, as deleting it
    /// did); a deleted library is handed to its purge job (<see cref="LibraryPurgeJob"/>) and can no longer be restored.
    /// </summary>
    public async Task WorkspacePurge(UserContext who, RecycleRequest req, CancellationToken ct = default)
    {
        foreach (var item in req.Items)
        {
            if (item.Type == "library")
            {
                await RequestLibraryPurge(who, item.Id, ct);
                continue;
            }
            var lib = await AdministeredLibrary(who, item, ct);
            Guid[] files;
            if (item.Type == "folder")
            {
                var f = await BinFolder(who, lib, item.Id, second: true, ct);
                await DemandPurgeTree(who, lib, f, ct);
                files = await db.Tx(async (_, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    var used = await PurgeBatch(tx, f.DeleteBatch!.Value, ct);
                    await audit.Write(who, "documents.folder_purged", "folder", f.Id.ToString(), new { f.Name }, lib.WorkspaceId, tx, ct);
                    return used;
                }, ct);
            }
            else
            {
                var d = await BinDocument(who, lib, item.Id, second: true, ct);
                if (!await docAccess.Allows(who, d, lib, Perm.DeleteItems, ct)) throw ApiException.Forbidden();
                files = await db.Tx(async (_, tx) =>
                {
                    await RequireWritable(tx, lib, ct);
                    var used = await PurgeDocuments(tx, [d.Id], ct);
                    await audit.Write(who, "documents.purged", "document", d.Id.ToString(), new { d.Name }, lib.WorkspaceId, tx, ct);
                    return used;
                }, ct);
            }
            await blobs.Collect(files, ct);
            access.InvalidateSecurables();
        }
    }

    /// <summary>The live library of an emptied item that the person administers (its second stage is theirs).</summary>
    private async Task<LibraryRow> AdministeredLibrary(UserContext who, RecycleItem item, CancellationToken ct)
    {
        var libraryId = await db.Scalar<Guid?>(item.Type == "folder"
            ? "select library_id from docs.folders where id = @id and purged_at is not null"
            : "select library_id from docs.documents where id = @id and purged_at is not null", new { id = item.Id }, ct);
        var lib = libraryId is { } l ? await db.One<LibraryRow>("select * from docs.libraries where id = @l and deleted_at is null", new { l }, ct) : null;
        if (lib is null) throw ApiException.NotFound("مورد در سطل بازیافت پیدا نشد.");
        await access.Demand(who, lib.SecurableId, Perm.ManageWorkspace, ct, "سطل بازیافت فضای کاری دسترسی «مدیریت فضای کاری» لازم دارد.");
        return lib;
    }

    /// <summary>A deleted library the person may restore or delete for good («مدیریت فضای کاری» on it), not yet being purged.</summary>
    private async Task<LibraryRow> DeletedLibrary(UserContext who, Guid id, CancellationToken ct)
    {
        var lib = await db.One<LibraryRow>("select * from docs.libraries where id = @id and deleted_at is not null", new { id }, ct)
                  ?? throw ApiException.NotFound("کتابخانه در سطل بازیافت پیدا نشد.");
        await access.Demand(who, lib.SecurableId, Perm.ManageWorkspace, ct, "بازگرداندن یا حذف همیشگی کتابخانه دسترسی «مدیریت فضای کاری» لازم دارد.");
        if (lib.PurgeRequestedAt is not null) throw ApiException.Conflict("این کتابخانه در حال حذف همیشگی است.", "purging");
        return lib;
    }

    private async Task RestoreLibrary(UserContext who, Guid id, CancellationToken ct)
    {
        var lib = await DeletedLibrary(who, id, ct);
        try
        {
            await db.Tx(async (c, tx) =>
            {
                await RequireWritable(tx, lib, ct);
                var still = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                    select exists(select 1 from docs.libraries where id = @id and deleted_at is not null and purge_requested_at is null for update)
                    """, new { id }, ct));
                if (!still) throw ApiException.Conflict("این کتابخانه در حال حذف همیشگی است.", "purging");
                // its key was given to a library made meanwhile: it comes back under the next free one
                var key = lib.Key;
                for (var i = 2; await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from docs.libraries where key = @key and deleted_at is null)", new { key }, ct)); i++)
                    key = $"{lib.Key}-{i}";
                await c.ExecuteAsync(tx.Cmd("update docs.libraries set deleted_at = null, deleted_by = null, key = @key where id = @id", new { id, key }, ct));
                await audit.Write(who, "documents.library_restored", "library", id.ToString(), new { lib.Name, key, previousKey = lib.Key }, lib.WorkspaceId, tx, ct);
            }, ct);
        }
        catch (PostgresException e) when (e.SqlState == "23505")
        {
            throw ApiException.Conflict("کلید این کتابخانه هم‌زمان به کتابخانهٔ دیگری داده شد؛ دوباره تلاش کنید.", "exists");
        }
        access.InvalidateSecurables();
    }

    private async Task RequestLibraryPurge(UserContext who, Guid id, CancellationToken ct)
    {
        var lib = await DeletedLibrary(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(tx, lib, ct);
            if (await c.ExecuteAsync(tx.Cmd("update docs.libraries set purge_requested_at = now() where id = @id and deleted_at is not null and purge_requested_at is null",
                    new { id }, ct)) == 0)
                throw ApiException.Conflict("این کتابخانه در حال حذف همیشگی است.", "purging");
            await QueueLibraryPurge(queue, tx, id, who.User?.Id, ct);
            await audit.Write(who, "documents.library_purge_requested", "library", id.ToString(), new { lib.Key, lib.Name }, lib.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>Queues the purge of a deleted library (its row marked purge_requested_at in the same transaction).</summary>
    internal static Task QueueLibraryPurge(JobQueue queue, NpgsqlTransaction tx, Guid libraryId, Guid? by, CancellationToken ct) =>
        queue.Enqueue(Lanes.System, LibraryPurgeJob.KindName, new { libraryId }, new EnqueueOptions(OwnerId: by, DedupeKey: "docs.library_purge:" + libraryId), tx, ct);

    /// <summary>What purging a delete batch removes: the deleted folders of its tree and the deleted documents in them
    /// (or deleted with it).</summary>
    private async Task<(List<FolderRow> Folders, List<DocumentRow> Docs)> BatchContent(Guid batch, CancellationToken ct)
    {
        var folders = (await db.Query<FolderRow>("""
            select * from docs.folders where deleted_at is not null and path && array(select id from docs.folders where delete_batch = @batch)
            """, new { batch }, ct)).ToList();
        var docs = (await db.Query<DocumentRow>("""
            select * from docs.documents where deleted_at is not null and (folder_id = any(@folders) or delete_batch = @batch)
            """, new { folders = folders.Select(f => f.Id).ToArray(), batch }, ct)).ToList();
        return (folders, docs);
    }

    /// <summary>Deletes deleted documents for good (a document restored meanwhile stays; <paramref name="anyState"/>: the
    /// documents of a deleted library, whatever their own state) with their versions, chunks and unique securables.
    /// Returns the files their versions used, for <see cref="BlobStore.Collect"/> once the transaction committed.</summary>
    internal static async Task<Guid[]> PurgeDocuments(NpgsqlTransaction tx, Guid[] ids, CancellationToken ct, bool anyState = false)
    {
        var c = tx.Connection!;
        var files = (await c.QueryAsync<Guid>(tx.Cmd("""
            select distinct v.blob_id from docs.document_versions v join docs.documents d on d.id = v.document_id
            where d.id = any(@ids) and (@anyState or d.deleted_at is not null)
            """, new { ids, anyState }, ct))).ToArray();
        var secs = (await c.QueryAsync<Guid?>(tx.Cmd("delete from docs.documents where id = any(@ids) and (@anyState or deleted_at is not null) returning securable_id",
                new { ids, anyState }, ct)))
            .Where(s => s is not null).Select(s => s!.Value).ToArray();
        if (secs.Length > 0) await c.ExecuteAsync(tx.Cmd("delete from iam.securables where id = any(@secs)", new { secs }, ct));
        return files;
    }

    /// <summary>
    /// Deletes a deleted folder tree for good: every deleted folder and document under it (whatever recycle-bin entry
    /// they belong to), then the unique securables. Something live inside (left by an upload that raced the delete
    /// before uploads locked their folder) is never purged with it: the purge stops with a message instead.
    /// </summary>
    internal static async Task<Guid[]> PurgeBatch(NpgsqlTransaction tx, Guid batch, CancellationToken ct)
    {
        var c = tx.Connection!;
        var roots = (await c.QueryAsync<Guid>(tx.Cmd("select id from docs.folders where delete_batch = @batch for update", new { batch }, ct))).ToArray();
        if (roots.Length == 0) return [];
        await RefuseLiveInside(tx, roots, ct);
        var folders = (await c.QueryAsync<Guid>(tx.Cmd("select id from docs.folders where path && @roots and deleted_at is not null", new { roots }, ct))).ToArray();
        var docs = (await c.QueryAsync<Guid>(tx.Cmd("""
            select id from docs.documents where (folder_id = any(@folders) or delete_batch = @batch) and deleted_at is not null
            """, new { folders, batch }, ct))).ToArray();
        var files = await PurgeDocuments(tx, docs, ct);
        var secs = (await c.QueryAsync<Guid>(tx.Cmd("select securable_id from docs.folders where id = any(@folders) and securable_id is not null", new { folders }, ct))).ToArray();
        await c.ExecuteAsync(tx.Cmd("delete from docs.folders where id = any(@folders)", new { folders }, ct));
        if (secs.Length > 0) await c.ExecuteAsync(tx.Cmd("delete from iam.securables where id = any(@secs)", new { secs }, ct));
        return files;
    }

    /// <summary>A deleted tree that still holds something live is neither emptied nor purged: 409 naming it.</summary>
    private static async Task RefuseLiveInside(NpgsqlTransaction tx, Guid[] roots, CancellationToken ct)
    {
        var live = await tx.Connection!.ExecuteScalarAsync<string?>(tx.Cmd("""
            select name from (
              select f.name from docs.folders f where f.path && @roots and f.deleted_at is null
              union all
              select d.name from docs.documents d join docs.folders f on f.id = d.folder_id where f.path && @roots and d.deleted_at is null) x
            limit 1
            """, new { roots }, ct));
        if (live is not null)
            throw ApiException.Conflict($"«{live}» درون این پوشهٔ حذف‌شده هنوز حذف نشده است؛ آن را به پوشهٔ دیگری منتقل یا حذف کنید.", "live_items");
    }
}
