using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Print;

public sealed record PrintTemplateInput(string? Name, JsonObject? Body, bool? IsDefault);
public sealed record RecordPrintRequest(Guid? TemplateId);
public sealed record PrintPreviewRequest(JsonObject? Body);

/// <summary>A print made: its id, its file and the file's name.</summary>
public sealed record PrintFile(Guid Id, byte[] Bytes, string FileName);

public sealed class PrintTemplateRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public JsonObject Body { get; set; } = new();
    public bool IsDefault { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// Prints of records (docs/spec/MODULES.md §1 «چاپ»): a record as a PDF by one of its form's print templates (or the built-in
/// layout), drawn for the person who prints it — what they may read of it, masked as they see it — with a verification QR
/// carrying the keyed hash of the record version (<see cref="PrintSeal"/>). Printing needs «خروجی و چاپ» on the record, or
/// owning it, as before; every print is kept with the record (<c>forms.record_prints</c>, its file in core.blobs) and audited
/// <c>record.printed</c> — in an archived workspace too: a print is a read of the record, it changes nothing there. The file
/// goes later only to those who may print the record and see everything it shows (<see cref="Downloadable"/>,
/// <see cref="PrintBlobAccess"/>) — of an earlier version of the record, only to those who may read its history
/// (<see cref="VersionReadable"/>) —, and every read of it is audited <c>record.print_downloaded</c> (<see cref="PrintReadAudit"/>).
/// Templates are designed with «طراحی فرم و فهرست» and audited <c>form.print_template_*</c>, frozen with the form in an
/// archived workspace; their preview shows labels, never a record.
/// </summary>
public sealed class RecordPrints(Db db, FormStore forms, RecordStore records, RecordSecurity security, FormValidator validator, BlobStore blobs,
    SettingsService settings, AuditService audit, PrintSeal seal)
{
    public const string NoPrint = "اجازهٔ چاپ این رکورد را ندارید.";
    public const string NoDesign = "طراحی قالب چاپ به دسترسی «طراحی فرم و فهرست» نیاز دارد.";
    private const string BadTemplate = "قالب چاپ درست نیست.";
    private const string NoTemplate = "قالب چاپ پیدا نشد.";
    /// <summary>The largest picture of an image field drawn, and the most pictures of one print.</summary>
    private const long MaxImageBytes = 8 * 1024 * 1024;
    private const int MaxImages = 24;
    /// <summary>What the pictures of one print may cost together: the pixels of PNG files decoded, and the bytes of picture data
    /// the file holds. A picture past either is left out (its file's name is shown), so a record's pictures never make a print
    /// heavy for the server whoever uploads them.</summary>
    internal const long MaxImagesPixels = 48_000_000;
    internal const long MaxImagesData = 48L * 1024 * 1024;

    /// <summary>«خروجی و چاپ» on the record, or owning it (the rule of the record page's print since the start).</summary>
    public static bool CanPrint(UserContext who, Guid? ownerId, Perm perms) =>
        who.IsSystem || perms.Has(Perm.ExportData) || (who.User is { } u && ownerId == u.Id);

    /// <summary>
    /// Whether the version of the record a print shows is one the reader may read: the record as it is now, or — for a print
    /// of an earlier version, whose values may have been corrected since — the record's history, as on its page
    /// (<see cref="RecordStore.History"/>: «مشاهدهٔ نسخه‌ها», or owning the record).
    /// </summary>
    public static bool VersionReadable(UserContext who, Guid? ownerId, Perm perms, int printVersion, int recordVersion) =>
        printVersion == recordVersion || who.IsSystem || perms.Has(Perm.ViewVersions) || (who.User is { } u && ownerId == u.Id);

    // ------------------------------------------------------------------------------------------------ printing

    public async Task<PrintFile> Print(UserContext who, FormRow form, Guid recordId, Guid? templateId, string siteUrl, CancellationToken ct)
    {
        who.Require();
        var (row, schema, _) = await records.Readable(who, form, recordId, ct: ct);
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        if (!CanPrint(who, row.OwnerId, perms)) throw AccessService.Refusal(row.SecurableId ?? form.SecurableId, NoPrint);
        // no FormStore.RequireWritable: a record of an archived workspace stays readable, and so printable — the print kept is
        // the log of a read (as its audit is), it changes nothing of the workspace; its templates are frozen with the form
        var (layout, template) = await Layout(form, templateId, ct);

        var current = (await forms.Current(form, ct)).Parsed;
        var states = await security.FieldAccess(who, schema, current, ct);
        var canSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        var masked = new List<string>();
        var data = RecordSecurity.ForReader(row.Data, schema, current, canSensitive, states, masked);
        var images = await Images(recordId, schema, data, masked, ct);
        var brand = await PdfBrand.Load(settings, blobs, ct);

        var id = Uuid7.New();
        var printedAt = AuditSigned.Now();
        var hash = seal.Hash(row);
        var url = $"{siteUrl.TrimEnd('/')}/verify/{PrintSeal.Token(id, hash)}";
        var status = SystemFields.StatusLabels.GetValueOrDefault(row.Status, row.Status);
        var values = new RecordValues(schema, data, masked, states, validator, images, key => key switch
        {
            "$number" => row.Number ?? "",
            "$title" => row.Title ?? "",
            "$status" => status,
            "$createdAt" => Jalali.Format(row.CreatedAt, withTime: true, persianDigits: true),
            "$updatedAt" => Jalali.Format(row.UpdatedAt, withTime: true, persianDigits: true),
            "$submittedAt" => row.SubmittedAt is { } submitted ? Jalali.Format(submitted, withTime: true, persianDigits: true) : "",
            "$createdBy" => row.CreatedByName ?? "",
            "$updatedBy" => row.UpdatedByName ?? "",
            "$owner" => row.OwnerName ?? "",
            "$form" => form.Title,
            "$org" => brand.Name,
            "$today" => Jalali.Format(printedAt, persianDigits: true),
            "$printedBy" => who.DisplayName,
            "$version" => PrintText.Fa(row.Version),
            _ => "",
        });
        var head = new PrintHead(form.Title, brand, row.Number, status, row.SubmittedAt ?? row.CreatedAt, who.DisplayName, printedAt, url);
        var bytes = RecordPdf.Document(layout, head, values);
        var fileName = RecordPdf.FileName(form.Title, row.Number);
        var blob = await blobs.Save(new MemoryStream(bytes), fileName, RecordPdf.ContentType, who.Id, ct);

        var shown = values.Shown.Order(StringComparer.Ordinal).ToArray();
        var maskedShown = masked.Where(values.Shown.Contains).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_prints (id, record_id, form_id, form_version, record_version, template_id, template_name, content_hash, key_id,
                                                 blob_id, shown, masked, printed_by, printed_at)
                values (@id, @recordId, @formId, @formVersion, @recordVersion, @templateId, @templateName, @hash, @keyId, @blobId, @shown, @masked, @by, @printedAt)
                """, new
            {
                id, recordId, formId = form.Id, formVersion = row.FormVersion, recordVersion = row.Version, templateId = template?.Id,
                templateName = template?.Name, hash, keyId = seal.KeyId, blobId = blob.Id, shown, masked = maskedShown, by = who.Id, printedAt,
            }, ct));
            await audit.Write(who, "record.printed", "record", recordId.ToString(), new
            {
                form = form.Key, row.Number, print = id, format = "pdf", template = template?.Name, recordVersion = row.Version, masked = maskedShown,
            }, form.WorkspaceId, tx, ct);
        }, ct);
        return new PrintFile(id, bytes, fileName);
    }

    /// <summary>The template asked for (one of this form's), else the form's default, else the built-in layout.</summary>
    private async Task<(PrintLayout Layout, PrintTemplateRow? Row)> Layout(FormRow form, Guid? templateId, CancellationToken ct)
    {
        const string cols = "select id, name, body, is_default, updated_at from forms.print_templates";
        var row = templateId is { } tid
            ? await db.One<PrintTemplateRow>($"{cols} where id = @tid and form_id = @formId and deleted_at is null", new { tid, formId = form.Id }, ct)
              ?? throw ApiException.NotFound(NoTemplate)
            : await db.One<PrintTemplateRow>($"{cols} where form_id = @formId and is_default and deleted_at is null", new { formId = form.Id }, ct);
        return (row is null ? PrintLayout.Default : PrintLayout.Parse(row.Body), row);
    }

    /// <summary>The pictures of the record's image and signature fields the reader sees unmasked: files of this record only
    /// (<c>forms.record_files</c>), JPEG or PNG, each at most 8 MB, together within <see cref="MaxImagesPixels"/> and
    /// <see cref="MaxImagesData"/> in the form's order.</summary>
    private async Task<Dictionary<Guid, PdfImage>> Images(Guid recordId, ParsedSchema schema, JsonObject data, IReadOnlyCollection<string> masked, CancellationToken ct)
    {
        var images = new Dictionary<Guid, PdfImage>();
        var wanted = new List<Guid>();
        foreach (var f in schema.Fields.Where(f => f.Type is "image" or "signature"))
            if (!masked.Contains(f.Key) && data[f.Key] is JsonObject file && Guid.TryParse(J.Str(file, "id"), out var id)) wanted.Add(id);
        if (wanted.Count == 0) return images;
        var own = (await db.Query<Guid>("select blob_id from forms.record_files where record_id = @recordId and blob_id = any(@ids)",
            new { recordId, ids = wanted.Distinct().ToArray() }, ct)).ToHashSet();
        long pixels = MaxImagesPixels, bytes = MaxImagesData;
        foreach (var id in wanted.Distinct().Where(own.Contains).Take(MaxImages))
        {
            if (await blobs.Get(id, ct) is not { Size: > 0 and <= MaxImageBytes } blob) continue;
            try
            {
                if (PdfImage.TryRead(await File.ReadAllBytesAsync(blobs.PathOf(await blobs.Here(blob, ct)), ct), pixels, bytes) is not { } image) continue;
                images[id] = image;
                pixels -= image.DecodedPixels;
                bytes -= image.Bytes;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the file is gone from the disk: its name is shown */ }
        }
        return images;
    }

    // ------------------------------------------------------------------------------------------------ prints of a record

    private sealed class PrintRow
    {
        public Guid Id { get; set; }
        public int FormVersion { get; set; }
        public int RecordVersion { get; set; }
        public string? TemplateName { get; set; }
        public Guid BlobId { get; set; }
        public string[] Shown { get; set; } = [];
        public string[] Masked { get; set; } = [];
        public DateTime PrintedAt { get; set; }
        public string? PrintedByName { get; set; }
    }

    /// <summary>The prints of a record, newest first, for those who may print it: when, by whom, by which template, of which
    /// version, and the file for those who may take it (<see cref="VersionReadable"/>, <see cref="Downloadable"/>).</summary>
    public async Task<List<JsonObject>> List(UserContext who, FormRow form, Guid recordId, CancellationToken ct)
    {
        who.Require();
        var (row, _, _) = await records.Readable(who, form, recordId, ct: ct);
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        if (!CanPrint(who, row.OwnerId, perms)) throw AccessService.Refusal(row.SecurableId ?? form.SecurableId, NoPrint);
        var current = (await forms.Current(form, ct)).Parsed;
        var prints = await db.Query<PrintRow>("""
            select p.id, p.form_version, p.record_version, p.template_name, p.blob_id, p.shown, p.masked, p.printed_at, u.display_name as printed_by_name
            from forms.record_prints p left join iam.users u on u.id = p.printed_by
            where p.record_id = @recordId
            order by p.printed_at desc, p.id desc
            limit 200
            """, new { recordId }, ct);
        var states = new Dictionary<int, (ParsedSchema Schema, Dictionary<string, string> States)>();
        var list = new List<JsonObject>();
        foreach (var p in prints)
        {
            if (!states.TryGetValue(p.FormVersion, out var version))
            {
                var schema = (await forms.Version(form.Id, p.FormVersion, ct))?.Parsed ?? current;
                states[p.FormVersion] = version = (schema, await security.FieldAccess(who, schema, current, ct));
            }
            var download = VersionReadable(who, row.OwnerId, perms, p.RecordVersion, row.Version)
                           && Downloadable(who, perms, p.Shown, p.Masked, version.Schema, current, version.States);
            list.Add(new JsonObject
            {
                ["id"] = p.Id, ["templateName"] = p.TemplateName, ["recordVersion"] = p.RecordVersion, ["current"] = p.RecordVersion == row.Version,
                ["printedAt"] = p.PrintedAt, ["printedByName"] = p.PrintedByName, ["canDownload"] = download, ["blobId"] = download ? p.BlobId : null,
            });
        }
        return list;
    }

    /// <summary>
    /// Whether a print's file may go to a reader who may print the record: none of the fields it shows hidden for them, and
    /// «دیدن داده‌های حساس» when it shows unmasked a field sensitive now (in the version it printed or the current one).
    /// </summary>
    public static bool Downloadable(UserContext who, Perm perms, IReadOnlyCollection<string> shown, IReadOnlyCollection<string> masked,
        ParsedSchema schema, ParsedSchema current, IReadOnlyDictionary<string, string> states)
    {
        if (shown.Any(k => states.GetValueOrDefault(k) == "hidden")) return false;
        if (who.IsSystem || perms.Has(Perm.ViewSensitive)) return true;
        return !shown.Any(k => !masked.Contains(k) && (RecordSecurity.SensitiveDef(schema.Field(k), current.Field(k)) is not null
                                                       || RecordSecurity.SensitiveCells(schema.Field(k), current.Field(k)).Count > 0));
    }

    // ------------------------------------------------------------------------------------------------ verification

    private sealed class VerifyRow
    {
        public Guid Id { get; set; }
        public Guid RecordId { get; set; }
        public Guid FormId { get; set; }
        public int RecordVersion { get; set; }
        public byte[] ContentHash { get; set; } = [];
        public string KeyId { get; set; } = "";
        public DateTime PrintedAt { get; set; }
        public string FormTitle { get; set; } = "";
    }

    /// <summary>
    /// What anyone holding a printed record learns from its QR: whether the server made such a print (its id and hash, compared
    /// in fixed time), of which form and record number, when, of which version of the record, and whether the record is still
    /// that version (its hash recomputed) — never a value of the record, its title or who printed it.
    /// </summary>
    public async Task<JsonObject> Verify(string token, CancellationToken ct)
    {
        if (!PrintSeal.TryRead(token, out var printId, out var part)) return new JsonObject { ["valid"] = false };
        var p = await db.One<VerifyRow>("""
            select p.id, p.record_id, p.form_id, p.record_version, p.content_hash, p.key_id, p.printed_at, f.title as form_title
            from forms.record_prints p join forms.forms f on f.id = p.form_id
            where p.id = @printId
            """, new { printId }, ct);
        if (p is null || !PrintSeal.Matches(p.ContentHash, part)) return new JsonObject { ["valid"] = false };
        var row = await records.Find(p.FormId, p.RecordId, includeDeleted: true, ct);
        var deleted = row is null || row.DeletedAt is not null;
        // under another master key the record's hash cannot be made again: whether it changed is not known
        bool? unchanged = deleted ? false : seal.KeyId == p.KeyId ? CryptographicOperations.FixedTimeEquals(seal.Hash(row!), p.ContentHash) : null;
        var general = await settings.Get<GeneralSettings>(ct);
        return new JsonObject
        {
            ["valid"] = true,
            ["organization"] = string.IsNullOrWhiteSpace(general.OrgName) ? PdfBrand.Default.Name : general.OrgName,
            ["form"] = p.FormTitle,
            ["number"] = row?.Number,
            ["printedAt"] = p.PrintedAt,
            ["printedAtText"] = Jalali.Format(p.PrintedAt, withTime: true, persianDigits: true),
            ["recordVersion"] = p.RecordVersion,
            ["unchanged"] = unchanged,
            ["deleted"] = deleted,
        };
    }

    // ------------------------------------------------------------------------------------------------ templates

    public async Task<List<JsonObject>> Templates(FormRow form, CancellationToken ct) =>
        (await db.Query<PrintTemplateRow>("""
            select id, name, body, is_default, updated_at from forms.print_templates
            where form_id = @formId and deleted_at is null
            order by is_default desc, name, id
            """, new { formId = form.Id }, ct))
        .Select(t => new JsonObject
        {
            ["id"] = t.Id, ["name"] = t.Name, ["isDefault"] = t.IsDefault, ["body"] = t.Body.DeepClone(), ["updatedAt"] = t.UpdatedAt,
        }).ToList();

    /// <summary>The schemas a template's fields come from: the published version and the draft the designer is editing.</summary>
    private async Task<List<ParsedSchema>> Schemas(FormRow form, CancellationToken ct)
    {
        var schemas = new List<ParsedSchema> { ParsedSchema.Parse(form.DraftSchema) };
        var current = await forms.Current(form, ct);
        if (current.Version is not null) schemas.Add(current.Parsed);
        return schemas;
    }

    public async Task<Guid> SaveTemplate(UserContext who, FormRow form, Guid? id, PrintTemplateInput input, CancellationToken ct)
    {
        who.Require();
        var errors = PrintLayout.Check(input.Name, input.Body, await Schemas(form, ct));
        if (errors.Count > 0) throw ApiException.Validation(errors, BadTemplate);
        var name = PersianText.Clean(input.Name!.Trim());
        var body = Normalized(input.Body!);
        var tid = id ?? Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            // one save of a form's templates at a time: at most one stays its default
            await c.ExecuteAsync(tx.Cmd("select 1 from forms.forms where id = @formId for no key update", new { formId = form.Id }, ct));
            if (input.IsDefault == true)
                await c.ExecuteAsync(tx.Cmd("update forms.print_templates set is_default = false where form_id = @formId and is_default and id <> @tid",
                    new { formId = form.Id, tid }, ct));
            if (id is null)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into forms.print_templates (id, form_id, name, body, is_default, created_by, updated_by)
                    values (@tid, @formId, @name, @body, @isDefault, @by, @by)
                    """, new { tid, formId = form.Id, name, body = new Jsonb(body), isDefault = input.IsDefault == true, by = who.Id }, ct));
            else if (await c.ExecuteAsync(tx.Cmd("""
                    update forms.print_templates
                    set name = @name, body = @body, is_default = coalesce(@isDefault, is_default), updated_by = @by, updated_at = now()
                    where id = @tid and form_id = @formId and deleted_at is null
                    """, new { tid, formId = form.Id, name, body = new Jsonb(body), isDefault = input.IsDefault, by = who.Id }, ct)) == 0)
                throw ApiException.NotFound(NoTemplate);
            await audit.Write(who, id is null ? "form.print_template_created" : "form.print_template_updated", "form", form.Id.ToString(),
                new { form = form.Key, template = tid, name, isDefault = input.IsDefault, blocks = (body["blocks"] as JsonArray)?.Count }, form.WorkspaceId, tx, ct);
        }, ct);
        return tid;
    }

    public async Task DeleteTemplate(UserContext who, FormRow form, Guid id, CancellationToken ct)
    {
        who.Require();
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("""
                update forms.print_templates set deleted_at = now(), is_default = false, updated_by = @by, updated_at = now()
                where id = @id and form_id = @formId and deleted_at is null
                returning name
                """, new { id, formId = form.Id, by = who.Id }, ct)) ?? throw ApiException.NotFound(NoTemplate);
            await audit.Write(who, "form.print_template_deleted", "form", form.Id.ToString(), new { form = form.Key, template = id, name }, form.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>A template as its designer sees it before saving: the form's draft, each value its label, no record and no QR.</summary>
    public async Task<byte[]> Preview(UserContext who, FormRow form, JsonObject? body, CancellationToken ct)
    {
        who.Require();
        var errors = PrintLayout.Check("پیش‌نمایش", body, await Schemas(form, ct));
        if (errors.Count > 0) throw ApiException.Validation(errors, BadTemplate);
        var brand = await PdfBrand.Load(settings, blobs, ct);
        var now = DateTime.UtcNow;
        var values = new SampleValues(ParsedSchema.Parse(form.DraftSchema),
            key => key switch
            {
                "$form" => form.Title,
                "$org" => brand.Name,
                "$today" => Jalali.Format(now, persianDigits: true),
                "$printedBy" => who.DisplayName,
                _ => PrintLayout.SystemKeys.TryGetValue(key, out var label) ? $"‹{label}›" : "",
            });
        return RecordPdf.Document(PrintLayout.Parse(body), new PrintHead(form.Title, brand, "‹شماره›", "‹وضعیت›", now, who.DisplayName, now, null), values);
    }

    /// <summary>A body as stored: its known keys only, texts as written, lists trimmed.</summary>
    private static JsonObject Normalized(JsonObject body)
    {
        var blocks = new JsonArray();
        foreach (var b in (body["blocks"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var o = new JsonObject { ["type"] = J.Str(b, "type") };
            foreach (var key in new[] { "text", "title", "field" })
                if (J.Str(b, key) is { } v && !string.IsNullOrWhiteSpace(v)) o[key] = key == "text" ? v : v.Trim();
            foreach (var key in new[] { "fields", "columns", "labels" })
                if (b[key] is JsonArray a && a.Count > 0)
                    o[key] = new JsonArray(a.Select(J.Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => (JsonNode?)JsonValue.Create(s!.Trim())).ToArray());
            blocks.Add(o);
        }
        return new JsonObject { ["orientation"] = J.Str(body, "orientation") == "landscape" ? "landscape" : "portrait", ["blocks"] = blocks };
    }
}
