using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Modules;

namespace Raval.Modules.Search;

/// <summary>
/// Finding work (docs/spec/WORK.md §E): the header search across records, cases, documents, forms and workspaces
/// (<see cref="SearchService"/>). Reads only: each group is trimmed by its own module's rules inside the query.
/// </summary>
public sealed class SearchModule : IModule
{
    public int Order => 85;
    public string Name => "search";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton(SearchLimits.Default);
        services.AddSingleton<FormSchemas>();
        services.AddScoped<SearchService>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/search", "search");

        // GET /api/search?q=…&limit=… → { q, groups: [{ kind, label, items, more, timedOut }] }
        g.MapGet("/", async (string? q, int? limit, UserContext who, SearchService search, CancellationToken ct) =>
            Results.Ok(await search.Search(who, q, limit, ct)));
    }
}
