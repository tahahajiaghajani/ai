using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Storage;

namespace Raval.Modules.Documents;

/// <summary>
/// Documents & RAG («اسناد» and «پرسش از اسناد»): libraries with SharePoint-like versioning, check-out and content
/// approval, ingestion (extraction, chunking, embeddings) on the ingest lane, permission-trimmed hybrid search and
/// answers with citations. API: /api/libraries, /api/documents, /api/rag.
/// </summary>
public sealed class DocumentsModule : IModule
{
    public int Order => 50;
    public string Name => "documents";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<DocAccess>();
        services.AddSingleton<VectorIndexes>();
        services.AddSingleton<Retriever>();
        services.AddSingleton<LibraryService>();
        services.AddScoped<DocumentService>();
        services.AddSingleton<RagService>();
        services.AddScoped<IBlobAccess, DocumentBlobAccess>();
        services.AddJobHandler<IngestJob>();
        services.AddJobHandler<EmbedJob>();
        services.AddJobHandler<EmbedSweepJob>();
        services.AddJobHandler<SummaryJob>();
        services.AddJobHandler<RecyclePurgeJob>();
        services.AddRecurringJob(EmbedSweepJob.KindName, Lanes.Ingest, TimeSpan.FromMinutes(10));
        services.AddDailyJob(RecyclePurgeJob.KindName, Lanes.System, _ => Task.FromResult<string?>("03:20"));
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        LibraryEndpoints.Map(api.Group("/libraries", "documents"));
        DocumentEndpoints.Map(api.Group("/documents", "documents"));
        RagEndpoints.Map(api.Group("/rag", "documents"));
    }
}

/// <summary>Files of document versions through /api/files/{id}: the person must see the document (the version they
/// see, or an older one with «مشاهدهٔ نسخه‌ها») and may export it («خروجی و چاپ»), since that endpoint downloads.</summary>
public sealed class DocumentBlobAccess(Db db, DocAccess docAccess) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct)
    {
        var refs = (await db.Query<(Guid DocumentId, Guid VersionId, string Status)>("""
            select v.document_id, v.id, v.status from docs.document_versions v join docs.documents d on d.id = v.document_id
            where v.blob_id = @blobId and d.deleted_at is null limit 20
            """, new { blobId }, ct)).ToList();
        foreach (var (documentId, versionId, status) in refs)
        {
            var d = await db.One<DocumentRow>("select * from docs.documents where id = @documentId", new { documentId }, ct);
            var lib = d is null ? null : await db.One<LibraryRow>("select * from docs.libraries where id = @id and deleted_at is null", new { id = d.LibraryId }, ct);
            if (d is null || lib is null) continue;
            var visible = await docAccess.VisibleVersion(who, documentId, lib, ct: ct);
            if (visible is null) continue;
            var ok = versionId == visible ||
                     (await docAccess.Allows(who, d, lib, Perm.ViewVersions, ct) && (visible == d.CurrentVersionId || status == DocStatus.Published));
            if (ok && await docAccess.Allows(who, d, lib, Perm.ExportData, ct)) return true;
        }
        return false;
    }
}
