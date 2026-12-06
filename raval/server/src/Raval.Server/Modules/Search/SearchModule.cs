using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Modules;

namespace Raval.Modules.Search;

/// <summary>
/// Finding work (docs/spec/WORK.md §E): the header search across records, cases, documents, forms and workspaces
/// (<see cref="SearchService"/>) and «کارهای من», the person's records across every form with «به من بسپار»
/// (<see cref="MyWork"/>). Each list is trimmed by its own module's rules inside the query; the one change, «به من
/// بسپار», goes through the forms module's record patch path.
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
        services.AddScoped<MyWork>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/search", "search");

        // GET /api/search?q=…&limit=… → { q, groups: [{ kind, label, items, more, timedOut }] }
        g.MapGet("/", async (string? q, int? limit, UserContext who, SearchService search, CancellationToken ct) =>
            Results.Ok(await search.Search(who, q, limit, ct)));

        var work = api.Group("/me/work", "search");

        // GET /api/me/work?tab=all|owned|assigned|watching|mentioned&page=&pageSize= → { tab, page, pageSize, total, counts, items }
        work.MapGet("/", async (string? tab, int? page, int? pageSize, UserContext who, MyWork mine, CancellationToken ct) =>
            Results.Ok(await mine.List(who, tab, page, pageSize, ct)));

        // POST /api/me/work/assign { formId, recordId, expectedVersion } → the record patch's answer + { field, label, changed }
        work.MapPost("/assign", async (AssignToMeInput input, UserContext who, MyWork mine, CancellationToken ct) =>
            Results.Ok(await mine.AssignToMe(who, input, ct)));
    }
}
