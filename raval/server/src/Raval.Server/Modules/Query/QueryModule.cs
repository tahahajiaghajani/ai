using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Modules;

namespace Raval.Modules.Query;

public sealed record RqlParseRequest(string? Text, Guid? FormId, string? DatasetKey);
public sealed record RqlTranslateRequest(string? Question, Guid? FormId, string? DatasetKey);

/// <summary>
/// RQL («زبان پرس‌وجوی روال», docs/RQL_FA.md) for the web: the fields of a form or report dataset as RQL sees them,
/// parsing (condition, sort, Persian errors with positions, canonical text) and natural Persian questions → RQL through
/// the AI gateway (shown to the person before it runs; without AI the input stays manual). Spec: docs/spec/WORK.md §B.
/// </summary>
public sealed class QueryModule : IModule
{
    public int Order => 75;
    public string Name => "query";

    public void ConfigureServices(IServiceCollection services, RavalOptions options) => services.AddScoped<RqlService>();

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/query", "query");

        // fields for the editor (autocomplete, colouring) — the same list the server parses with
        g.MapGet("/rql/fields", async (Guid? formId, string? datasetKey, UserContext who, RqlService rql, CancellationToken ct) =>
            Results.Ok((await rql.Source(who, formId, datasetKey, ct)).Fields.Select(RqlService.Describe)));

        g.MapPost("/rql/parse", async (RqlParseRequest req, UserContext who, RqlService rql, CancellationToken ct) =>
            Results.Ok(await rql.Parse(who, req, ct)));

        g.MapPost("/rql/translate", async (RqlTranslateRequest req, UserContext who, RqlService rql, CancellationToken ct) =>
            Results.Ok(await rql.Translate(who, req, ct)));
    }
}
