using Raval.App;
using Raval.Core.Modules;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer;

/// <summary>
/// The composer («ساخت کامل با هوش مصنوعی»): a whole process — forms, BPMN, who does each step — from a Persian
/// description, previewed and created in one click (docs/spec/COMPOSER.md). Endpoints under /api/processes/composer.
/// </summary>
public sealed class ComposerModule : IModule
{
    // after forms (30), processes (40) and AI (60): it uses all three
    public int Order => 90;
    public string Name => "composer";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddScoped<IComposerCatalog, ComposerCatalog>();
        services.AddScoped<IComposerDirectory, ComposerDirectory>();
        services.AddScoped<IPlanCompiler, PlanCompiler>();
        ComposerPipelineServices.Add(services, options);
    }

    public void MapEndpoints(IEndpointRouteBuilder api) => ComposerPipelineServices.Map(api);
}
