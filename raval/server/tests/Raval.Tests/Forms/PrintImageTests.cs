using System.Net;
using System.Net.Http.Json;
using Raval.Core.Access;
using Raval.Modules.Forms.Print;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Forms;

/// <summary>Tests that measure what the whole process allocates: never in parallel with others.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationMeasured
{
    public const string Name = "allocation measured";
}

/// <summary>
/// The pictures of a record's print cost the server what they show, whoever uploads them: a PNG whose data inflates to far
/// more than its picture is inflated only as far as the picture needs, and the pictures of one print are decoded and kept
/// within a budget (<see cref="RecordPrints.MaxImagesPixels"/>, <see cref="RecordPrints.MaxImagesData"/>), past which they are
/// left out.
/// </summary>
[Collection(AllocationMeasured.Name)]
public class PrintImageTests(TestApp app) : IClassFixture<TestApp>
{
    private static Task<HttpResponseMessage> Print(HttpClient c, Guid formId, Guid recordId) =>
        c.PostAsJsonAsync($"/api/forms/{formId}/records/{recordId}/print", new { templateId = (Guid?)null });

    private static int Images(byte[] pdf)
    {
        using var doc = PdfReader.Open(pdf);
        return doc.GetPages().Sum(p => p.GetImages().Count());
    }

    [DbFact]
    public async Task A_submitters_picture_cannot_make_their_print_inflate_without_bound()
    {
        await app.CreateUser("pimg_admin", admin: true, displayName: "مدیر");
        var submitterId = await app.CreateUser("pimg_submitter", displayName: "متقاضی");
        var admin = await app.Login("pimg_admin");
        var ws = await FormsKit.Workspace(admin, "pimg");
        var form = await FormsKit.Form(admin, ws, "pimg_photos",
            """{"components":[{"type":"text","key":"customer","label":"نام مشتری"},{"type":"image","key":"photo","label":"تصویر مدرک"}]}""");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, form), submitterId, BuiltinLevels.Submit.Id);   // their own records only
        var submitter = await app.Login("pimg_submitter");

        // one pixel in front of 128 MB of zeros: a file of about 127 KB that an image field takes
        var bomb = PdfImageTests.Bomb(128);
        var photo = await FormsKit.Upload(submitter, "photo.png", bomb, "image/png");
        var rid = Guid.Parse((await FormsKit.Create(submitter, form, new { customer = "متقاضی", photo = new { id = photo.ToString() } }))["id"]!.GetValue<string>());

        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var r = await Print(submitter, form, rid);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.True(allocated < 64L << 20, $"the owner's print of a record holding a {bomb.Length / 1024} KB PNG allocated {allocated >> 20} MB on the server");
        // the picture it declares is drawn
        Assert.Equal(1, Images(await r.Content.ReadAsByteArrayAsync()));
    }

    [DbFact]
    public async Task The_pictures_of_one_print_are_decoded_within_a_budget()
    {
        await app.CreateUser("pimg_admin2", admin: true, displayName: "مدیر");
        var admin = await app.Login("pimg_admin2");
        var ws = await FormsKit.Workspace(admin, "pimg_budget");
        var form = await FormsKit.Form(admin, ws, "pimg_scans", """
            {"components":[{"type":"image","key":"a","label":"برگ یکم"},{"type":"image","key":"b","label":"برگ دوم"},{"type":"image","key":"c","label":"برگ سوم"}]}
            """);
        // three pictures of about 24 million pixels each (small files: zeros): two fit the print's budget of 48 million
        var a = await FormsKit.Upload(admin, "a.png", PdfImageTests.Bomb(92, 4000, 6000), "image/png");
        var b = await FormsKit.Upload(admin, "b.png", PdfImageTests.Bomb(92, 4000, 5999), "image/png");
        var c = await FormsKit.Upload(admin, "c.png", PdfImageTests.Bomb(92, 4000, 5998), "image/png");
        Assert.True(4000L * 6000 + 4000L * 5999 <= RecordPrints.MaxImagesPixels && 4000L * 6000 + 4000L * 5999 + 4000L * 5998 > RecordPrints.MaxImagesPixels);
        var rid = Guid.Parse((await FormsKit.Create(admin, form, new
        {
            a = new { id = a.ToString(), name = "a.png" }, b = new { id = b.ToString(), name = "b.png" }, c = new { id = c.ToString(), name = "c.png" },
        }))["id"]!.GetValue<string>());

        var r = await Print(admin, form, rid);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var pdf = await r.Content.ReadAsByteArrayAsync();
        Assert.Equal(2, Images(pdf));
        // the one left out is named by its file instead, in the form's order
        var text = PdfText.All(pdf);
        Assert.Contains("c.png", text);
        Assert.DoesNotContain("a.png", text);
        Assert.DoesNotContain("b.png", text);
    }
}
