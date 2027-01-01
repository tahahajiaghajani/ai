using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Core.Storage;

namespace Raval.Core.Pdf;

/// <summary>The organisation as the files the server makes name it at the top of their pages: its name and logo (the
/// «عمومی» settings; a logo that is no PNG or JPEG, or cannot be read, is left out).</summary>
public sealed record PdfBrand(string Name, PdfImage? Logo)
{
    public static readonly PdfBrand Default = new("سازمان", null);

    /// <summary>The largest logo file read (a logo is a small picture; a huge one would only slow every file down).</summary>
    private const long MaxLogoBytes = 4 * 1024 * 1024;

    public static async Task<PdfBrand> Load(SettingsService settings, BlobStore blobs, CancellationToken ct)
    {
        var general = await settings.Get<GeneralSettings>(ct);
        var name = string.IsNullOrWhiteSpace(general.OrgName) ? Default.Name : PersianText.Clean(general.OrgName);
        PdfImage? logo = null;
        if (general.LogoBlobId is { } id && await blobs.Get(id, ct) is { } blob && blob.Size is > 0 and <= MaxLogoBytes)
        {
            try { logo = PdfImage.TryRead(await File.ReadAllBytesAsync(blobs.PathOf(await blobs.Here(blob, ct)), ct)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { logo = null; }
        }
        return new PdfBrand(name, logo);
    }
}
