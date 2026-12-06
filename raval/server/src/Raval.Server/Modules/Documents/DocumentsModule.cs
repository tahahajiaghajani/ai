using Raval.App;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Modules;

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
        services.AddSingleton<DocumentActivity>();
        services.AddSingleton<AiGovernance>();
        // no IBlobAccess: /api/files/{id} shows a file inline with the type its uploader gave and skips the documents'
        // audit, so document files are served only by /api/documents/{id}/preview (safe types, sandbox, «خروجی و چاپ»)
        // and /download (attachment, audited)
        services.AddJobHandler<IngestJob>();
        services.AddJobHandler<EmbedJob>();
        services.AddJobHandler<EmbedSweepJob>();
        services.AddJobHandler<SummaryJob>();
        services.AddJobHandler<RecyclePurgeJob>();
        services.AddJobHandler<LibraryReindexJob>();
        services.AddJobHandler<LibrarySummaryJob>();
        services.AddJobHandler<LibraryPurgeJob>();
        services.AddScoped<ISearchRebuild, DocsSearchRebuild>();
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
