using Raval.Core.Access;
using Raval.Core.Resources;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms;

/// <summary>
/// /api/forms/{id}/records/bulk — bulk changes to records (docs/spec/WORK.md §F, <see cref="BulkOps"/>): start one on the
/// chosen records or on all records matching a query, follow its progress, read its report and cancel it; and
/// <c>POST /api/forms/{id}/records/export</c> for the chosen records. Registered and mapped by <see cref="FormsModule"/>.
/// </summary>
public static class BulkEndpoints
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<BulkOps>();
        services.AddJobHandler<BulkJob>();
        services.AddJobHandler<BulkSweepJob>();
        services.AddRecurringJob(BulkSweepJob.KindName, Lanes.Engine, TimeSpan.FromMinutes(1));
        services.AddJobHandler<BulkCleanupJob>();
        services.AddDailyJob(BulkCleanupJob.KindName, Lanes.System, _ => Task.FromResult<string?>("03:50"));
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

        g.MapPost("/{id:guid}/records/bulk", async (Guid id, BulkInput input, UserContext who, FormStore forms, BulkOps bulk, CancellationToken ct) =>
            Results.Ok(await bulk.Start(who, await Visible(forms, who, id, ct), input, ct)));

        g.MapGet("/{id:guid}/records/bulk", async (Guid id, UserContext who, FormStore forms, BulkOps bulk, CancellationToken ct) =>
            Results.Ok(await bulk.Mine(who, await Visible(forms, who, id, ct), ct)));

        g.MapGet("/{id:guid}/records/bulk/{bid:guid}", async (Guid id, Guid bid, UserContext who, FormStore forms, BulkOps bulk, CancellationToken ct) =>
            Results.Ok(await bulk.Get(who, await Visible(forms, who, id, ct), bid, ct)));

        g.MapGet("/{id:guid}/records/bulk/{bid:guid}/items", async (Guid id, Guid bid, string? status, int? page, int? pageSize, UserContext who, FormStore forms,
            BulkOps bulk, CancellationToken ct) =>
            Results.Ok(await bulk.Items(who, await Visible(forms, who, id, ct), bid, status, page ?? 1, pageSize ?? 50, ct)));

        g.MapPost("/{id:guid}/records/bulk/{bid:guid}/cancel", async (Guid id, Guid bid, UserContext who, FormStore forms, BulkOps bulk, Notifier notifier,
            CancellationToken ct) =>
            Results.Ok(await bulk.Cancel(who, await Visible(forms, who, id, ct), bid, notifier, ct)));

        // the chosen records (within the page's query), or all the query matches, as the export of the list
        g.MapPost("/{id:guid}/records/export", async (Guid id, BulkExportInput input, UserContext who, FormStore forms, ExcelIo excel, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            if (input.Ids is { Count: > BulkOps.MaxRecords }) throw ApiException.BadRequest("بیش از ۵٬۰۰۰ رکورد انتخاب شده است؛ برای خروجی همهٔ رکوردهای فهرست، خروجی کل فهرست را بگیرید.");
            var ids = input.Ids is { Count: > 0 } chosen ? chosen.Distinct().ToArray() : null;
            if (input.Ids is { Count: 0 }) throw ApiException.BadRequest("هیچ رکوردی انتخاب نشده است.");
            var (bytes, name, type) = await excel.Export(who, form, (input.Query ?? new BulkQuery()).ToList(ids), input.Format, ct);
            return Results.File(bytes, type, name);
        }).RequireRateLimiting(HeavyWork.Files);
    }
}
