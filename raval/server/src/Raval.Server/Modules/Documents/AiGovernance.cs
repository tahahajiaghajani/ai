using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Identity;

namespace Raval.Modules.Documents;

/// <summary>A read grant on a library's ACL, as the review before turning its AI on lists it.</summary>
public sealed record AiReviewGrant(string PrincipalType, Guid? PrincipalId, string Name, string Level, int People, bool Ai, bool Conditional, bool Large);

/// <summary>What turning a library's AI on would open up: who reads it (each grant with the people behind it; grants
/// to everyone or to large groups marked), how many of its folders and documents carry their own permissions, and
/// warnings in Persian.</summary>
public sealed record AiReview(string Sensitivity, bool AiEnabled, int ActiveUsers, int Readers, List<AiReviewGrant> Grants,
    int UniqueFolders, int UniqueDocuments, List<string> Warnings);

/// <summary>
/// Governance of AI over a library (docs/spec/MODULES.md): the AI switch (off for a new library), the classification
/// (confidential and secret libraries never reach a model) and the people the AI is off for. Changing any of them
/// needs «مدیریت دسترسی» on the library (on the workspace when a library is created with them) and is audited; turning
/// the AI on is audited with the access review of <see cref="Review"/>, which the settings show before it is saved.
/// </summary>
public sealed class AiGovernance(Db db, AccessService access, PrincipalDirectory directory)
{
    /// <summary>A grant reaching at least this many people (or half of the active users) counts as large, as in the
    /// administration's oversharing report.</summary>
    public const int LargeGroup = 100;
    /// <summary>Folders and documents with their own permissions above which the review asks for a look first.</summary>
    public const int UniqueLimit = 50;
    public const int MaxExclusions = 200;

    public static readonly string[] Sensitivities = ["public", "internal", "confidential", "secret"];
    private static readonly string[] Keys = ["aiEnabled", "sensitivity", "aiExcluded"];

    public const string NeedsManagePermissions = "روشن و خاموش کردن هوش مصنوعی کتابخانه، طبقه‌بندی آن و استثناهای هوش مصنوعی دسترسی «مدیریت دسترسی» می‌خواهد.";

    public static string SensitivityName(string s) => s switch
    {
        "public" => "عمومی",
        "confidential" => "محرمانه",
        "secret" => "سری",
        _ => "داخلی",
    };

    private static string TypeName(string type) => type switch
    {
        "user" => "کاربر",
        "group" => "گروه",
        "org_unit" => "واحد",
        "role" => "سمت",
        _ => "همهٔ کاربران",
    };

    /// <summary>A change that leaves out the governance keys keeps them: people without «مدیریت دسترسی» never get the
    /// exclusions, and a client that does not know the keys changes nothing of them.</summary>
    public static JsonObject? KeepUnsent(JsonObject? json, LibrarySettings current)
    {
        if (json is null || Keys.All(json.ContainsKey)) return json;
        var copy = json.DeepClone().AsObject();
        var now = current.ToJson();
        foreach (var key in Keys)
            if (!copy.ContainsKey(key)) copy[key] = now[key]?.DeepClone();
        return copy;
    }

    /// <summary>The AI switch, the classification or the exclusions differ.</summary>
    public static bool Changed(LibrarySettings a, LibrarySettings b) =>
        a.AiEnabled != b.AiEnabled || a.Sensitivity != b.Sensitivity || !Set(a).SetEquals(Set(b));

    /// <summary>Not the defaults of a new library (which needs «مدیریت دسترسی» on the workspace).</summary>
    public static bool Chosen(LibrarySettings s) => Changed(s, new LibrarySettings());

    private static HashSet<(string, Guid)> Set(LibrarySettings s) =>
        s.AiExcluded.Where(x => x.Id is not null).Select(x => (x.Type, x.Id!.Value)).ToHashSet();

    /// <summary>Checks the exclusions and names them from the directory. One that no longer exists is dropped when it was
    /// already there and refused when it is new.</summary>
    public async Task Resolve(LibrarySettings s, LibrarySettings? current, CancellationToken ct = default)
    {
        var wanted = new List<AiExclusion>();
        var seen = new HashSet<(string, Guid)>();
        foreach (var x in s.AiExcluded)
        {
            var type = (x.Type ?? "").Trim();
            if (type is not ("user" or "group" or "org_unit" or "role") || x.Id is not { } id)
                throw ApiException.Validation(new Dictionary<string, string[]> { ["aiExcluded"] = ["هر استثنای هوش مصنوعی یک کاربر، گروه، واحد یا سمت است."] });
            if (seen.Add((type, id))) wanted.Add(new AiExclusion { Type = type, Id = id });
        }
        if (wanted.Count > MaxExclusions)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["aiExcluded"] = [$"حداکثر {DocText.Fa(MaxExclusions)} استثنا برای هوش مصنوعی یک کتابخانه."] });
        if (wanted.Count == 0) { s.AiExcluded = []; return; }
        Guid[] Of(string type) => wanted.Where(x => x.Type == type).Select(x => x.Id!.Value).ToArray();
        var names = (await db.Query<(string Type, Guid Id, string Name)>("""
            select 'user', id, display_name from iam.users where id = any(@users) and deleted_at is null
            union all select 'group', id, name from iam.groups where id = any(@groups) and deleted_at is null
            union all select 'org_unit', id, name from iam.org_units where id = any(@units) and deleted_at is null
            union all select 'role', id, name from iam.roles where id = any(@roles)
            """, new { users = Of("user"), groups = Of("group"), units = Of("org_unit"), roles = Of("role") }, ct))
            .ToDictionary(x => (x.Type, x.Id), x => x.Name);
        var before = current is null ? [] : Set(current);
        var result = new List<AiExclusion>();
        foreach (var x in wanted)
        {
            var key = (x.Type, x.Id!.Value);
            if (names.TryGetValue(key, out var name)) result.Add(new AiExclusion { Type = x.Type, Id = x.Id, Name = name });
            else if (!before.Contains(key))
                throw ApiException.Validation(new Dictionary<string, string[]> { ["aiExcluded"] = [$"{TypeName(x.Type)} انتخاب‌شده برای استثنای هوش مصنوعی پیدا نشد."] });
        }
        s.AiExcluded = result;
    }

    /// <summary>The access review of a library before its AI is turned on.</summary>
    public async Task<AiReview> Review(LibraryRow lib, CancellationToken ct = default)
    {
        var s = lib.Parsed;
        var aclId = (await access.Securable(lib.SecurableId, ct))?.AclId ?? lib.SecurableId;
        var active = (int)await db.Scalar<long>("select count(*) from iam.users where deleted_at is null and status = 'active'", ct: ct);
        var rows = await db.Query<GrantRow>("""
            select ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants, pl.name as level, pl.permissions,
                   (ra.condition is not null or ra.row_filter is not null) as conditional,
                   coalesce(u.display_name, g.name, ou.name, r.name) as name
            from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
            left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
            left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
            left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
            left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
            where ra.securable_id = @aclId and ra.effect = 'allow' and (pl.permissions & @view) <> 0
              and (ra.valid_to is null or ra.valid_to > now())
            order by ra.principal_type = 'everyone' desc, pl.sort, name
            """, new { aclId, view = (long)Perm.ViewItems }, ct);
        var grants = new List<AiReviewGrant>();
        var readers = new HashSet<Guid>();
        var warnings = new List<string>();
        if (s.Closed) warnings.Add($"این کتابخانه {SensitivityName(s.Sensitivity)} است و هوش مصنوعی برای آن روشن نمی‌شود.");
        foreach (var g in rows)
        {
            var people = await directory.UsersOf(g.PrincipalType, g.PrincipalId, g.ScopeUnitId, g.IncludeDescendants, ct);
            readers.UnionWith(people);
            var large = g.PrincipalType == "everyone" || people.Count >= LargeGroup || (active >= 20 && people.Count >= active * 0.5);
            var ai = ((Perm)g.Permissions).Has(Perm.UseAi);
            var name = g.PrincipalType == "everyone" ? "همهٔ کاربران" : g.Name ?? "(حذف‌شده)";
            grants.Add(new AiReviewGrant(g.PrincipalType, g.PrincipalId, name, g.Level, people.Count, ai, g.Conditional, large));
            if (!large || !ai) continue;
            warnings.Add(g.PrincipalType == "everyone"
                ? $"همهٔ کاربران ({DocText.Fa(people.Count)} نفر) اسناد این کتابخانه را می‌خوانند و پاسخ‌های هوش مصنوعی همهٔ آن‌ها از این اسناد هم ساخته خواهد شد."
                : $"{TypeName(g.PrincipalType)} «{name}» با {DocText.Fa(people.Count)} نفر اسناد این کتابخانه را می‌خواند و پاسخ‌های هوش مصنوعی آن‌ها از این اسناد هم ساخته خواهد شد.");
        }
        var folders = (int)await db.Scalar<long>("""
            select count(*) from docs.folders f join iam.securables x on x.id = f.securable_id
            where f.library_id = @id and f.deleted_at is null and not x.inherits
            """, new { id = lib.Id }, ct);
        var documents = (int)await db.Scalar<long>("""
            select count(*) from docs.documents d join iam.securables x on x.id = d.securable_id
            where d.library_id = @id and d.deleted_at is null and not x.inherits
            """, new { id = lib.Id }, ct);
        if (folders + documents >= UniqueLimit)
            warnings.Add($"دسترسی {DocText.Fa(folders + documents)} پوشه و سند این کتابخانه جداگانه تعیین شده است؛ پیش از روشن کردن هوش مصنوعی آن‌ها را بازبینی کنید.");
        return new AiReview(s.Sensitivity, s.AiEnabled, active, readers.Count, grants, folders, documents, warnings);
    }

    /// <summary>Audits what changed of the governance and labels the library's securables with its classification
    /// (inside the change's transaction).</summary>
    public async Task Record(UserContext who, AuditService audit, LibraryRow lib, LibrarySettings? before, LibrarySettings after, NpgsqlTransaction tx,
        CancellationToken ct = default)
    {
        var id = lib.Id.ToString();
        if ((before?.Sensitivity ?? "internal") != after.Sensitivity)
        {
            await MarkSensitivity(tx, lib.Id, after.Sensitivity, ct);
            await audit.Write(who, "documents.library_classified", "library", id, new { lib.Name, from = before?.Sensitivity ?? "internal", to = after.Sensitivity },
                lib.WorkspaceId, tx, ct);
        }
        if (after.AiEnabled && before?.AiEnabled != true)
        {
            var review = await Review(new LibraryRow { Id = lib.Id, SecurableId = lib.SecurableId, Settings = after.ToJson() }, ct);
            await audit.Write(who, "documents.library_ai_enabled", "library", id, new
            {
                lib.Name,
                review.Readers,
                large = review.Grants.Where(g => g.Large).Select(g => new { g.PrincipalType, g.PrincipalId, g.Name, g.People }),
                uniqueItems = review.UniqueFolders + review.UniqueDocuments,
                review.Warnings,
            }, lib.WorkspaceId, tx, ct);
        }
        else if (!after.AiEnabled && before?.AiEnabled == true)
            await audit.Write(who, "documents.library_ai_disabled", "library", id, new { lib.Name }, lib.WorkspaceId, tx, ct);
    }

    /// <summary>Writes the library's classification to its securable and to those of its folders and documents
    /// (iam.securables.sensitivity, what the administration's access reports show).</summary>
    public static Task MarkSensitivity(NpgsqlTransaction tx, Guid libraryId, string sensitivity, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("""
            update iam.securables x set sensitivity = @sensitivity
            where x.sensitivity is distinct from @sensitivity and x.id in (
                select securable_id from docs.libraries where id = @libraryId
                union all select securable_id from docs.folders where library_id = @libraryId and securable_id is not null
                union all select securable_id from docs.documents where library_id = @libraryId and securable_id is not null)
            """, new { libraryId, sensitivity }, ct));

    /// <summary>A folder's or document's new securable takes its library's classification.</summary>
    public static Task Label(NpgsqlTransaction tx, Guid securableId, LibraryRow lib, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("update iam.securables set sensitivity = @s where id = @securableId",
            new { securableId, s = lib.Parsed.Sensitivity }, ct));

    private sealed class GrantRow
    {
        public string PrincipalType { get; set; } = "";
        public Guid? PrincipalId { get; set; }
        public Guid? ScopeUnitId { get; set; }
        public bool IncludeDescendants { get; set; }
        public string Level { get; set; } = "";
        public long Permissions { get; set; }
        public bool Conditional { get; set; }
        public string? Name { get; set; }
    }
}
