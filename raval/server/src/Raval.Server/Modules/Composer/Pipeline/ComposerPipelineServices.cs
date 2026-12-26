using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Modules.Composer.Reading;
using Raval.Modules.Composer.Store;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>The orchestration of the composer (docs/spec/COMPOSER.md §2, §5, §6): its store, job, agents, commit and
/// retention, and its endpoints under /api/processes/composer — every one of them a person's own, in a session.</summary>
public static class ComposerPipelineServices
{
    public static void Add(IServiceCollection services, RavalOptions options)
    {
        services.AddScoped<ComposerStore>();
        services.AddScoped<ComposerAgents>();
        services.AddScoped<IComposerReader, ComposerReader>();
        services.AddScoped<ComposerPipeline>();
        services.AddScoped<ComposerService>();
        services.AddScoped<ComposerCommit>();
        services.AddJobHandler<ComposeJob>();
        services.AddJobHandler<ComposerCleanupJob>();
        services.AddDailyJob(ComposerCleanupJob.KindName, Lanes.System, _ => Task.FromResult<string?>(ComposerCleanupJob.At));
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/processes/composer", "processes");

        g.MapPost("/", async (ComposeRequest input, UserContext who, ComposerService composer, CancellationToken ct) =>
            Results.Ok(new { id = await composer.Start(who, input, ct) }));

        g.MapGet("/", async (UserContext who, ComposerService composer, CancellationToken ct) =>
            Results.Ok(await composer.List(who, ct)));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ComposerService composer, CancellationToken ct) =>
            Results.Ok(await composer.View(who, id, ct)));

        g.MapPost("/{id:guid}/answers", async (Guid id, ComposeAnswersRequest input, UserContext who, ComposerService composer, CancellationToken ct) =>
        {
            await composer.Answers(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/retry", async (Guid id, UserContext who, ComposerService composer, CancellationToken ct) =>
        {
            await composer.Retry(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/cancel", async (Guid id, UserContext who, ComposerService composer, CancellationToken ct) =>
        {
            await composer.Cancel(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/commit", async (Guid id, CommitRequest? input, UserContext who, ComposerCommit commit, CancellationToken ct) =>
            Results.Ok(await commit.Commit(who, id, input ?? new CommitRequest(null, null, null), ct)));
    }
}
