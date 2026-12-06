using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms;

/// <summary>
/// /api/forms/{id}/records/{rid}/… — collaboration on a record (docs/spec/WORK.md §D, <see cref="Collaboration"/>):
/// watchers (watch / unwatch), suggestions for @mentions in the comment box, and links to records of any forms.
/// Comments themselves (with their mentions) stay on the forms module's comment endpoints. Registered and mapped by
/// <see cref="FormsModule"/>.
/// </summary>
public static class CollabEndpoints
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<Collaboration>();
        services.AddJobHandler<WatchDigestJob>();
        services.AddRecurringJob(WatchDigestJob.KindName, Lanes.Notify, TimeSpan.FromSeconds(30));
    }

    /// <summary>The form, as FormEndpoints finds it: unknown to people who may not browse it.</summary>
    private static async Task<FormRow> Visible(FormStore forms, UserContext who, Guid id, CancellationToken ct)
    {
        var form = await forms.Require(id, ct);
        if (!(await forms.Perms(who, form, ct)).Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        return form;
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/forms", "forms");

        // ---- watchers
        g.MapGet("/{id:guid}/records/{rid:guid}/watchers", async (Guid id, Guid rid, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
            Results.Ok(await collab.Watchers(who, await Visible(forms, who, id, ct), rid, ct)));

        g.MapPost("/{id:guid}/records/{rid:guid}/watch", async (Guid id, Guid rid, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
        {
            await collab.Watch(who, await Visible(forms, who, id, ct), rid, true, ct);
            return Results.Ok(new { watching = true });
        });

        g.MapDelete("/{id:guid}/records/{rid:guid}/watch", async (Guid id, Guid rid, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
        {
            await collab.Watch(who, await Visible(forms, who, id, ct), rid, false, ct);
            return Results.Ok(new { watching = false });
        });

        // ---- @mentions: people who can read the record — with internal=true its internal comments — (for people who may
        // comment on it), and groups and org units (@«name»)
        g.MapGet("/{id:guid}/records/{rid:guid}/mentions", async (Guid id, Guid rid, string? q, bool? @internal, UserContext who, FormStore forms, Collaboration collab,
            CancellationToken ct) =>
            Results.Ok(await collab.MentionSuggestions(who, await Visible(forms, who, id, ct), rid, q, @internal == true, ct)));

        g.MapGet("/{id:guid}/records/{rid:guid}/mention-groups", async (Guid id, Guid rid, string? q, UserContext who, FormStore forms, Collaboration collab,
            CancellationToken ct) =>
            Results.Ok(await collab.GroupSuggestions(who, await Visible(forms, who, id, ct), rid, q, ct)));

        // ---- links
        g.MapGet("/{id:guid}/records/{rid:guid}/links", async (Guid id, Guid rid, bool? removed, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
            Results.Ok(await collab.Links(who, await Visible(forms, who, id, ct), rid, removed == true, ct)));

        g.MapPost("/{id:guid}/records/{rid:guid}/links", async (Guid id, Guid rid, LinkInput input, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
            Results.Ok(new { id = await collab.AddLink(who, await Visible(forms, who, id, ct), rid, input, ct) }));

        g.MapDelete("/{id:guid}/records/{rid:guid}/links/{lid:guid}", async (Guid id, Guid rid, Guid lid, UserContext who, FormStore forms, Collaboration collab, CancellationToken ct) =>
        {
            await collab.RemoveLink(who, await Visible(forms, who, id, ct), rid, lid, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
