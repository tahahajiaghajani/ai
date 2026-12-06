using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Print;

/// <summary>
/// Prints of records: <c>POST /api/forms/{id}/records/{rid}/print</c> (the PDF, kept and audited), <c>GET …/prints</c>, the
/// form's print templates (<c>/api/forms/{id}/print-templates</c>, their preview) and the public check of a print's QR
/// (<c>GET /api/verify/{token}</c>, no sign-in: the hash, never the data).
/// </summary>
public static class PrintEndpoints
{
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<PrintSeal>();
        services.AddScoped<RecordPrints>();
        services.AddScoped<IBlobAccess, PrintBlobAccess>();
        services.AddScoped<IBlobReadAudit, PrintReadAudit>();
    }

    private static async Task<FormRow> Visible(FormStore forms, UserContext who, Guid id, CancellationToken ct, Perm need = Perm.BrowseStructure)
    {
        var form = await forms.Require(id, ct);
        var p = await forms.Perms(who, form, ct);
        if (!p.Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد.");
        if (!p.Has(need)) throw AccessService.Refusal(form.SecurableId, RecordPrints.NoDesign);
        return form;
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/forms", "forms");

        g.MapGet("/{id:guid}/print-templates", async (Guid id, UserContext who, FormStore forms, RecordPrints prints, CancellationToken ct) =>
            Results.Ok(await prints.Templates(await Visible(forms, who, id, ct), ct)));

        g.MapPost("/{id:guid}/print-templates", async (Guid id, PrintTemplateInput input, UserContext who, FormStore forms, RecordPrints prints, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct, Perm.ManageLists);
            return Results.Ok(new { id = await prints.SaveTemplate(who, form, null, input, ct) });
        });

        g.MapPut("/{id:guid}/print-templates/{tid:guid}", async (Guid id, Guid tid, PrintTemplateInput input, UserContext who, FormStore forms, RecordPrints prints,
            CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct, Perm.ManageLists);
            return Results.Ok(new { id = await prints.SaveTemplate(who, form, tid, input, ct) });
        });

        g.MapDelete("/{id:guid}/print-templates/{tid:guid}", async (Guid id, Guid tid, UserContext who, FormStore forms, RecordPrints prints, CancellationToken ct) =>
        {
            await prints.DeleteTemplate(who, await Visible(forms, who, id, ct, Perm.ManageLists), tid, ct);
            return Results.Ok(new { ok = true });
        });

        // the template being designed, each value its label (no record): a file to look at, not kept
        g.MapPost("/{id:guid}/print-templates/preview", async (Guid id, PrintPreviewRequest input, UserContext who, FormStore forms, RecordPrints prints,
            CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct, Perm.ManageLists);
            return Results.File(await prints.Preview(who, form, input.Body, ct), RecordPdf.ContentType, RecordPdf.FileName(form.Title + " پیش‌نمایش", null));
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapPost("/{id:guid}/records/{rid:guid}/print", async (Guid id, Guid rid, RecordPrintRequest? input, UserContext who, FormStore forms,
            RecordPrints prints, SettingsService settings, RavalOptions options, CancellationToken ct) =>
        {
            var form = await Visible(forms, who, id, ct);
            // the QR opens the address people reach the server by: the «عمومی» settings' address, else the server's own name —
            // never the Host this request names, which its sender chooses
            var site = (await settings.Get<GeneralSettings>(ct)).SiteUrl(options.Server);
            var file = await prints.Print(who, form, rid, input?.TemplateId, site, ct);
            return Results.File(file.Bytes, RecordPdf.ContentType, file.FileName);
        }).RequireRateLimiting(HeavyWork.Files);

        g.MapGet("/{id:guid}/records/{rid:guid}/prints", async (Guid id, Guid rid, UserContext who, FormStore forms, RecordPrints prints, CancellationToken ct) =>
            Results.Ok(await prints.List(who, await Visible(forms, who, id, ct), rid, ct)));

        // anyone holding a printed record checks its QR, signed in or not
        api.MapGet("/verify/{token}", async (string token, RecordPrints prints, CancellationToken ct) => Results.Ok(await prints.Verify(token, ct)))
            .AllowAnonymous().WithTags("forms");
    }
}
