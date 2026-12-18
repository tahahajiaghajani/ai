using Raval.App;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>Stub of the orchestration workstream (docs/spec/COMPOSER.md §2, §5, §6): its services (store, job, AI stages,
/// commit) and its endpoints under /api/processes/composer.</summary>
public static class ComposerPipelineServices
{
    public static void Add(IServiceCollection services, RavalOptions options) { }

    public static void Map(IEndpointRouteBuilder api) { }
}
