using Raval.App;

namespace Raval.Core.Modules;

/// <summary>
/// A feature module. Every non-abstract implementation in the assembly is discovered at start-up (no central
/// registration file): it registers its services and maps its endpoints under /api.
/// </summary>
public interface IModule
{
    /// <summary>Lower runs first (core 0, identity 10, workspaces 20, forms 30, process 40, documents 50, ai 60, reports 70).</summary>
    int Order => 100;
    string Name { get; }
    void ConfigureServices(IServiceCollection services, RavalOptions options) { }
    void MapEndpoints(IEndpointRouteBuilder api) { }
}

public static class ModuleLoader
{
    public static IReadOnlyList<IModule> Discover() =>
        typeof(IModule).Assembly.GetTypes()
            .Where(t => typeof(IModule).IsAssignableFrom(t) && t is { IsAbstract: false, IsInterface: false })
            .Select(t => (IModule)Activator.CreateInstance(t)!)
            .OrderBy(m => m.Order).ThenBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
}

public static class EndpointExtensions
{
    /// <summary>Endpoints that need a signed-in person (the default for /api; anonymous ones call AllowAnonymous()).</summary>
    public static RouteGroupBuilder Group(this IEndpointRouteBuilder api, string prefix, string tag) =>
        api.MapGroup(prefix).WithTags(tag).RequireAuthorization();
}
