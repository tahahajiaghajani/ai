using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Modules.Documents;

/// <summary>Per-library behaviour (docs.libraries.settings), SharePoint style.</summary>
public sealed class LibrarySettings
{
    /// <summary>none (only the latest file is kept) | major (1.0, 2.0 …) | major_minor (drafts 1.1, 1.2 … published as 2.0).</summary>
    public string Versioning { get; set; } = "major";
    /// <summary>Major versions kept (0 = all); older ones that are neither current nor published are removed.</summary>
    public int MaxVersions { get; set; }
    /// <summary>A document must be checked out before a new version or metadata can be saved.</summary>
    public bool RequireCheckout { get; set; }
    /// <summary>Major versions wait for someone with «تأیید محتوا» before readers see them.</summary>
    public bool ContentApproval { get; set; }
    /// <summary>Per-library AI switch, off for a new library: its documents reach a model only while it is on — answers
    /// («پرسش از اسناد», «پرسش از همین سند»), summaries, embeddings and the reranker (plain search finds them by full text
    /// and trigrams while it is off). Holders of «مدیریت دسترسی» turn it on, after an access review
    /// (<see cref="AiGovernance"/>).</summary>
    public bool AiEnabled { get; set; }
    /// <summary>Summaries are generated in the background after indexing (needs <see cref="AiEnabled"/>).</summary>
    public bool AutoSummary { get; set; }
    /// <summary>Classification: public | internal | confidential | secret (also the sensitivity of the library's securables).
    /// Confidential and secret libraries never reach a model: no answers, summaries, embeddings or reranking.</summary>
    public string Sensitivity { get; set; } = "internal";
    /// <summary>People, groups, units (with their sub-units) and roles for whom the library's AI is off while it is on.</summary>
    public List<AiExclusion> AiExcluded { get; set; } = [];
    /// <summary>Typed metadata columns (field types of the form schema).</summary>
    public List<ColumnDef> Columns { get; set; } = [];
    /// <summary>Allowed extensions (".pdf"); empty = every type the storage settings allow.</summary>
    public List<string> AllowedExtensions { get; set; } = [];

    public bool Minor => Versioning == "major_minor";
    /// <summary>Confidential or secret: never given to a model.</summary>
    [JsonIgnore] public bool Closed => Sensitivity is "confidential" or "secret";
    /// <summary>Its documents may reach a model (the switch on, neither confidential nor secret): answers, summaries,
    /// embeddings and the reranker — for the people it is not off for (<see cref="AiExcluded"/>, DocAccess.AiRefusal).</summary>
    [JsonIgnore] public bool AiOpen => AiEnabled && !Closed;

    /// <summary><see cref="Closed"/> over the docs.libraries row <paramref name="alias"/> in SQL (jobs that see only rows).</summary>
    public static string ClosedSql(string alias) => $"coalesce({alias}.settings->>'sensitivity', 'internal') in ('confidential', 'secret')";

    /// <summary><see cref="AiOpen"/> over the docs.libraries row <paramref name="alias"/> in SQL (jobs that see only rows).</summary>
    public static string AiOpenSql(string alias) => $"(coalesce({alias}.settings->>'aiEnabled', 'false') = 'true' and not {ClosedSql(alias)})";

    /// <summary>The person is one of <see cref="AiExcluded"/>: the library's AI is off for them.</summary>
    public bool AiExcludes(PrincipalSet p) => AiExcluded.Any(x => x.Id is { } id && x.Type switch
    {
        "user" => id == p.UserId,
        "group" => p.Groups.Contains(id),
        "org_unit" => p.OrgUnitId == id || p.OrgUnitPath.Contains(id),
        "role" => p.Roles.Any(r => r.RoleId == id),
        _ => false,
    });

    public static LibrarySettings From(JsonNode? node)
    {
        if (node is null) return new();
        try { return node.Deserialize<LibrarySettings>(Json.Options) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public JsonObject ToJson() => JsonSerializer.SerializeToNode(this, Json.Options)!.AsObject();
}

/// <summary>Whom a library's AI is off for: a user, a group, an org unit (and its sub-units) or a role.</summary>
public sealed class AiExclusion
{
    public string Type { get; set; } = "";
    public Guid? Id { get; set; }
    /// <summary>Its name when it was chosen (written by the server).</summary>
    public string? Name { get; set; }
}

public sealed class ColumnDef
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "text";
    public bool Required { get; set; }
    public List<ColumnOption>? Options { get; set; }
    /// <summary>A line under the field telling people what to enter.</summary>
    public string? Help { get; set; }
    /// <summary>The value a new document gets when its upload leaves the column empty (typed like a value of the column;
    /// it also fills a required column).</summary>
    public JsonNode? Default { get; set; }
    /// <summary>Shown as a column of the library's document list.</summary>
    public bool ShowInList { get; set; } = true;
}

public sealed class ColumnOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

/// <summary>Module-wide settings (Administration → settings «documents»).</summary>
[SettingsSection("documents", Perm.ManageSystem)]
public sealed class DocumentSettings
{
    /// <summary>Days an item stays in the recycle bin before it is deleted for good.</summary>
    public int RecycleBinDays { get; set; } = 93;
    public int ChunkTargetTokens { get; set; } = 650;
    public int ChunkMaxTokens { get; set; } = 800;
    public int ChunkOverlapTokens { get; set; } = 80;
    /// <summary>Longest text extracted from one file (characters); the rest is not indexed.</summary>
    public int MaxExtractChars { get; set; } = 4_000_000;
    public int EmbedBatch { get; set; } = 32;
    /// <summary>Passages given to the model for one answer.</summary>
    public int RagContextChunks { get; set; } = 6;
    public int RagContextChars { get; set; } = 14_000;
    /// <summary>Below this relevance (0–1) the answer is «پاسخ در اسناد پیدا نشد».</summary>
    public double MinRelevance { get; set; } = 0.5;
    /// <summary>Cosine similarity of the embedding model that counts as relevant (depends on the model).</summary>
    public double MinVectorSimilarity { get; set; } = 0.55;
    public int MaxZipEntries { get; set; } = 2000;
    public int MaxZipTotalMb { get; set; } = 2048;
}

// ------------------------------------------------------------------------------------------------ rows

public sealed class LibraryRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public JsonObject? Settings { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }
    /// <summary>Set when its purge job was queued: the deleted library is no longer restored.</summary>
    public DateTime? PurgeRequestedAt { get; set; }

    private LibrarySettings? _parsed;
    public LibrarySettings Parsed => _parsed ??= LibrarySettings.From(Settings);
}

public sealed class FolderRow
{
    public Guid Id { get; set; }
    public Guid LibraryId { get; set; }
    public Guid? ParentId { get; set; }
    public string Name { get; set; } = "";
    public Guid? SecurableId { get; set; }
    public Guid[] Path { get; set; } = [];
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }
    public Guid? DeleteBatch { get; set; }
    /// <summary>Emptied from the library's recycle bin: waits in the workspace's bin (the second stage).</summary>
    public DateTime? PurgedAt { get; set; }
    public Guid? PurgedBy { get; set; }
}

public sealed class DocumentRow
{
    public Guid Id { get; set; }
    public Guid LibraryId { get; set; }
    public Guid? FolderId { get; set; }
    public string Name { get; set; } = "";
    public string? Title { get; set; }
    public string? Extension { get; set; }
    public Guid? CurrentVersionId { get; set; }
    public Guid? PublishedVersionId { get; set; }
    public string? VersionLabel { get; set; }
    public string Status { get; set; } = "published";
    public JsonObject? Metadata { get; set; }
    public string[] Tags { get; set; } = [];
    public Guid? SecurableId { get; set; }
    public Guid? ScopeSecurableId { get; set; }
    public Guid? CheckedOutBy { get; set; }
    public DateTime? CheckedOutAt { get; set; }
    public string? ContentType { get; set; }
    public long? Size { get; set; }
    public string? Summary { get; set; }
    public Guid? SummaryVersionId { get; set; }
    public string IndexStatus { get; set; } = "pending";
    public string? IndexError { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public Guid? DeletedBy { get; set; }
    public Guid? DeleteBatch { get; set; }
    /// <summary>Emptied from the library's recycle bin: waits in the workspace's bin (the second stage).</summary>
    public DateTime? PurgedAt { get; set; }
    public Guid? PurgedBy { get; set; }
}

public sealed class VersionRow
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public int Major { get; set; }
    public int Minor { get; set; }
    public string Label { get; set; } = "";
    public Guid BlobId { get; set; }
    public long Size { get; set; }
    public string? Comment { get; set; }
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public string Status { get; set; } = "published";
    public Guid? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? ApprovalComment { get; set; }
    public Guid? RestoredFrom { get; set; }
    public string IndexStatus { get; set; } = "pending";
    public string? IndexError { get; set; }
    public int? Pages { get; set; }
    public int? Chars { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public static class DocStatus
{
    public const string Draft = "draft";
    public const string Pending = "pending_approval";
    public const string Published = "published";
    public const string Rejected = "rejected";

    public static string Label(string s) => s switch
    {
        Draft => "پیش‌نویس",
        Pending => "در انتظار تأیید",
        Published => "منتشرشده",
        Rejected => "ردشده",
        _ => s,
    };
}
