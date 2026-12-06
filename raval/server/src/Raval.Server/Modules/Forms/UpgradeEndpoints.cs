using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms;

/// <summary>
/// Moving records to the current version of their form (<see cref="RecordStore.Upgrade"/>, docs/spec/MODULES.md §1):
/// <c>GET /api/forms/{id}/upgrade</c> — what moving the form's records involves (versions in use among the records the
/// person can read, fields dropped and added: the bulk move's dialog); <c>GET /api/forms/{id}/records/{rid}/upgrade</c> —
/// one record as the current version would hold it (its page); <c>POST /api/forms/{id}/records/{rid}/upgrade</c> — move it.
/// A bulk move is the bulk operation «upgrade» (<see cref="BulkOps"/>). Mapped by <see cref="FormsModule"/>.
/// </summary>
public static class UpgradeEndpoints
{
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

        g.MapGet("/{id:guid}/upgrade", async (Guid id, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
            Results.Ok(await records.UpgradePlan(who, await Visible(forms, who, id, ct), ct)));

        g.MapGet("/{id:guid}/records/{rid:guid}/upgrade", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordStore records, CancellationToken ct) =>
            Results.Ok(await records.UpgradePreview(who, await Visible(forms, who, id, ct), rid, ct)));

        g.MapPost("/{id:guid}/records/{rid:guid}/upgrade", async (Guid id, Guid rid, UpgradeInput input, UserContext who, FormStore forms, RecordStore records,
            CancellationToken ct) =>
            Results.Ok(await records.Upgrade(who, await Visible(forms, who, id, ct), rid, input, ct)));
    }
}
