using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;

namespace Raval.App.Web;

/// <summary>The web edition's own endpoints (docs/spec/WEB.md): live news, a pass over the queue, parts of an upload. They
/// do not exist on a server of one's own.</summary>
public sealed class WebModule : IModule
{
    public int Order => 95;
    public string Name => "web";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        if (options.Web.Enabled) services.AddSingleton<IWebUpkeep, BreakGlassUpkeep>();
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        if (!api.ServiceProvider.GetRequiredService<RavalOptions>().Web.Enabled) return;

        api.Group("/live", "web").MapGet("/", async (long? after, UserContext who, LiveFeed feed, JobWorker worker, CancellationToken ct) =>
        {
            var news = await feed.Read(who.Id, after, ct);
            // work that has waited since before the browser's last look: the pass that should have taken it was cut short, or
            // nobody asked for one — and regular rounds the timer should have come for long ago: none is set up
            var work = await worker.Waiting(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(90), ct);
            return Results.Ok(new { last = news.Last, missed = news.Missed, events = news.Events, work });
        });

        api.Group("/work", "web").MapPost("/tick", async (WebWork work) => Results.Ok(await work.Run(wanted: true)));

        api.Group("/uploads", "web").MapPut("/{id:guid}/{n:int}", async (Guid id, int n, HttpContext http, UserContext who, WebUploads uploads, CancellationToken ct) =>
        {
            await uploads.Put(who.Id, id, n, http.Request.Body, ct);
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>Tells the security officers and auditors of an emergency reset made in the database (iam.reset_admin,
/// iam.reset_security: migration 0620). A server of one's own hears of the commands' at once, on its listening connection.</summary>
internal sealed class BreakGlassUpkeep(BreakGlassAnnouncer announcer) : IWebUpkeep
{
    public TimeSpan Every => TimeSpan.FromMinutes(1);
    public Task Run(CancellationToken ct) => announcer.Announce(ct);
}
