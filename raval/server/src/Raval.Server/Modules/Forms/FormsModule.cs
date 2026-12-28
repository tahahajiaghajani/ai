using Raval.App;
using Raval.Core.Forms;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms;

/// <summary>
/// Forms & lists («فرم‌ها و فهرست‌ها»): form designer drafts, published versions, records with numbering, history,
/// comments, files and item-level permissions, row-level security, masking, saved views, search, Excel import/export,
/// expression indexes and AI helpers. Implements <see cref="IFormRecords"/> for the process engine and reports.
/// Spec: docs/spec/MODULES.md §1.
/// </summary>
public sealed class FormsModule : IModule
{
    public int Order => 30;
    public string Name => "forms";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<SchemaCache>();
        services.AddSingleton<ExprRunner>();
        services.AddSingleton<FormValidator>();
        services.AddSingleton<FormStore>();
        services.AddSingleton<RecordSecurity>();
        services.AddSingleton<RecordStore>();
        services.AddSingleton<IFormRecords>(sp => sp.GetRequiredService<RecordStore>());
        services.AddSingleton<ViewStore>();
        services.AddSingleton<RecordPatch>();
        services.AddSingleton<RecordQuery>();
        services.AddSingleton<RelatedRecords>();
        services.AddSingleton<ExcelIo>();
        services.AddSingleton<FormAi>();
        services.AddScoped<IBlobAccess, FormBlobAccess>();
        Print.PrintEndpoints.Register(services);
        services.AddJobHandler<IndexJob>();
        services.AddJobHandler<RetitleJob>();
        services.AddScoped<ISearchRebuild, RecordSearchRebuild>();
        CollabEndpoints.Register(services);
        BulkEndpoints.Register(services);
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        Print.PrintEndpoints.Map(api);
        FormEndpoints.Map(api);
        CollabEndpoints.Map(api);
        BulkEndpoints.Map(api);
        ContextEndpoints.Map(api);
        UpgradeEndpoints.Map(api);
    }
}
