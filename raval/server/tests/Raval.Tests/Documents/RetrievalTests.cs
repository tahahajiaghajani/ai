using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

public class RetrievalTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<(HttpClient Admin, Guid Ws)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        return (admin, await Workspace(admin, key));
    }

    [DbFact]
    public async Task HybridSearchFindsTheRightPassage()
    {
        var (admin, ws) = await Setup("hyb");
        var lib = await Library(admin, ws, "rules", new { aiEnabled = true }); // only a library whose AI is on is embedded
        var loan = await UploadId(admin, lib, "وام-ازدواج.txt",
            "ماده ۵- سقف تسهیلات قرض‌الحسنهٔ ازدواج برای هر یک از زوجین سیصد میلیون ریال است.\n\nتبصره - بازپرداخت در شصت قسط ماهانه انجام می‌شود.");
        var guarantee = await UploadId(admin, lib, "ضمانت‌نامه.txt", "ماده ۱- صدور ضمانت‌نامهٔ بانکی منوط به ارائهٔ وثیقهٔ ملکی یا سپردهٔ نقدی است.");
        await UploadId(admin, lib, "ارز.txt", "خرید و فروش ارز مسافرتی تنها در شعب ارزی و با ارائهٔ گذرنامه مجاز است.");
        await UploadId(admin, lib, "ساعت-کاری.txt", "ساعت کاری شعب از هفت و سی دقیقه تا چهارده است.");
        await WaitJobs(app);

        // the fake model's vector index was created at run time and every chunk of the library is embedded
        var name = VectorIndexes.Name("fake-embed", 64);
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.True(await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_indexes where schemaname = 'docs' and indexname = @name)", new { name }));
            var def = await c.ExecuteScalarAsync<string>("select indexdef from pg_indexes where indexname = @name", new { name });
            Assert.Contains("hnsw", def);
            Assert.Contains("vector(64)", def);
            Assert.Contains("'fake-embed'", def);
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
                select count(*) from docs.chunks c join docs.documents d on d.id = c.document_id
                where d.library_id = @lib and (c.embedding is null or c.embed_model <> 'fake-embed')
                """, new { lib }));
        }

        var scope = $"&workspaceId={ws}";
        var r = await Search(admin, "سقف وام ازدواج برای زوجین چقدر است؟", scope);
        Assert.True(r["found"]!.GetValue<bool>());
        Assert.True(r["vector"]!.GetValue<bool>());
        var top = r["results"]![0]!;
        Assert.True(loan == top["documentId"].G(), r.ToJsonString());
        Assert.NotNull(top["ranks"]!["fts"]);
        Assert.NotNull(top["ranks"]!["vector"]);
        Assert.StartsWith("ماده ۵", top["heading"].S());

        // written without the zero-width non-joiner, and with a typo (trigram leg)
        Assert.Equal(guarantee, (await Search(admin, "ضمانتنامه", scope))["results"]![0]!["documentId"].G());
        var typo = await Search(admin, "ضمانتنامع بانکی", scope);
        Assert.Equal(guarantee, typo["results"]![0]!["documentId"].G());
        Assert.NotNull(typo["results"]![0]!["ranks"]!["trgm"]);

        Assert.False((await Search(admin, "هزینهٔ پیک موتوری", scope))["found"]!.GetValue<bool>());
        Assert.Empty((await Search(admin, "آیا چیست؟", scope))["results"]!.AsArray());
    }

    /// <summary>
    /// A word written with or without its hamza carrier is the same word to the full-text leg (not only to the trigram
    /// or vector legs, which may or may not catch it): «رییس/رئیس», «مسوول/مسؤول/مسئول», «مسایل/مسائل», «پاییز/پائیز»,
    /// in passages and in the library's list search alike.
    /// </summary>
    [DbFact]
    public async Task SpellingsWithAndWithoutAHamzaFindEachOther()
    {
        var (admin, ws) = await Setup("hamza");
        var lib = await Library(admin, ws, "board");
        var board = await UploadId(admin, lib, "اختیارات رئیس هیئت مدیره.txt",
            "ماده ۳- رئیس هیئت مدیره مسئول برگزاری جلسات است و مسائل مالی را هر پائیز به مجمع گزارش می‌کند.");
        var other = await UploadId(admin, lib, "ساعت-کاری.txt", "ساعت کاری شعب از هفت و سی دقیقه تا چهارده است.");
        await WaitJobs(app);
        var scope = $"&workspaceId={ws}";
        foreach (var q in new[] { "رییس", "مسوول برگزاری", "مسؤول برگزاری", "مسایل مالی", "پاییز" })
        {
            var r = await Search(admin, q, scope);
            var top = r["results"]![0]!;
            Assert.True(board == top["documentId"].G(), q + ": " + r.ToJsonString());
            Assert.True(top["ranks"]!["fts"] is not null, $"«{q}»: the full-text leg did not find it: " + r.ToJsonString());
        }
        var list = await admin.GetJson($"/api/documents?libraryId={lib}&q={Uri.EscapeDataString("رییس")}");
        Assert.Equal([board], list["items"]!.AsArray().Select(d => d!["id"].G()));
        Assert.DoesNotContain((await admin.GetJson($"/api/documents?libraryId={lib}&q={Uri.EscapeDataString("مسوول")}"))["items"]!.AsArray(),
            d => d!["id"].G() == other);
    }

    [DbFact]
    public async Task TrimmingHappensInsideTheQueryNotAfterTopK()
    {
        var (admin, ws) = await Setup("trim");
        var lib = await Library(admin, ws, "deposits", new
        {
            columns = new object[] { new { key = "branch", label = "شعبه", type = "text" } },
        });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var readerId = await app.CreateUser("trim_reader");
        var branchId = await app.CreateUser("trim_branch");
        var reader = await app.Login("trim_reader");
        var branch = await app.Login("trim_branch");
        await Grant(admin, libSec, readerId, Read);
        await Grant(admin, libSec, branchId, Read, rowFilter: JsonNode.Parse("""{"field":"branch","op":"eq","value":"تهران"}"""));

        // 60 confidential documents rank exactly like the visible ones (same words): post-filtering a top-k would lose them
        var secretFolder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "محرمانه" }))["id"].G();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{secretFolder}/securable", new { }))["securableId"].G();
        await BreakInheritance(admin, folderSec);
        for (var i = 0; i < 60; i++)
            await UploadId(admin, lib, $"محرمانه-{i}.txt", $"نرخ سود سپرده ویژه مدیران شمارهٔ {i} محرمانه است.", secretFolder);
        var tehran = (await Upload(admin, lib, "تهران.txt", TestFiles.Utf8("نرخ سود سپرده کوتاه‌مدت شعب تهران ده درصد است."),
            fields: new() { ["metadata"] = """{"branch":"تهران"}""" }))["documentId"].G();
        var shiraz = (await Upload(admin, lib, "شیراز.txt", TestFiles.Utf8("نرخ سود سپرده کوتاه‌مدت شعب شیراز نه درصد است."),
            fields: new() { ["metadata"] = """{"branch":"شیراز"}""" }))["documentId"].G();
        await WaitJobs(app, 120);

        var forReader = DocumentIds(await Search(reader, "نرخ سود سپرده", "&limit=5"));
        Assert.Equal([tehran, shiraz], forReader.OrderBy(x => x == shiraz).ToList());
        var forBranch = DocumentIds(await Search(branch, "نرخ سود سپرده", "&limit=5"));
        Assert.Equal([tehran], forBranch);
        Assert.Equal(5, DocumentIds(await Search(admin, "نرخ سود سپرده", "&limit=5")).Count);

        // the same trimming in lists and counts
        Assert.Equal(2, (await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true"))["total"]!.GetValue<long>());
        Assert.Equal(1, (await branch.GetJson($"/api/documents?libraryId={lib}&recursive=true"))["total"]!.GetValue<long>());
        Assert.Equal(404, (int)(await branch.GetAsync($"/api/documents/{shiraz}")).StatusCode);
        var libs = (await reader.GetJson($"/api/libraries?workspaceId={ws}")).AsArray();
        Assert.Equal(2, libs.Single(l => l!["id"].G() == lib)!["documents"]!.GetValue<long>());

        // the service-level read check agrees for single documents
        var access = app.Services.GetRequiredService<DocAccess>();
        var libRow = (await access.Libraries(ids: [lib])).Single();
        var who = Raval.Core.Auth.UserContext.For(new Raval.Core.Auth.SessionUser(branchId, "trim_branch", "b", null, false, true, false, "t"));
        Assert.NotNull(await access.VisibleVersion(who, tehran, libRow));
        Assert.Null(await access.VisibleVersion(who, shiraz, libRow));
    }

    [DbFact]
    public async Task IdenticalPassagesAreShownOnce()
    {
        var (admin, ws) = await Setup("dup");
        var lib = await Library(admin, ws, "copies");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "رونوشت‌ها" }))["id"].G();
        const string text = "دستورالعمل افتتاح حساب جاری اشخاص حقوقی با ارائهٔ اساسنامه و آگهی تأسیس انجام می‌شود.";
        await UploadId(admin, lib, "اصل.txt", text);
        await UploadId(admin, lib, "رونوشت.txt", text, folder);
        await WaitJobs(app);
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.Equal(2, await c.ExecuteScalarAsync<long>("select count(*) from docs.chunks c join docs.documents d on d.id = c.document_id join docs.libraries l on l.id = d.library_id where l.workspace_id = @ws", new { ws }));
        var r = await Search(admin, "افتتاح حساب جاری اشخاص حقوقی", $"&workspaceId={ws}");
        Assert.Single(r["results"]!.AsArray());
    }

    [DbFact]
    public async Task DraftsAreSearchedOnlyByThoseWhoMaySeeThem()
    {
        var (admin, ws) = await Setup("draft");
        var lib = await Library(admin, ws, "approved", new { contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var readerId = await app.CreateUser("draft_reader");
        var approverId = await app.CreateUser("draft_approver");
        var reader = await app.Login("draft_reader");
        var approver = await app.Login("draft_approver");
        await Grant(admin, libSec, readerId, Read);
        await Grant(admin, libSec, approverId, Approve);

        var item = await Upload(admin, lib, "مصوبه.txt", TestFiles.Utf8("مصوبهٔ جدید هیئت‌مدیره دربارهٔ کارمزد حواله‌های پایا."));
        Assert.Equal("pending_approval", item["status"].S());
        await WaitJobs(app);
        Assert.Empty(DocumentIds(await Search(reader, "کارمزد حواله پایا")));
        Assert.Single(DocumentIds(await Search(approver, "کارمزد حواله پایا")));

        await approver.PostJson($"/api/documents/{item["documentId"].G()}/approve", new { versionId = await CurrentVersion(approver, item["documentId"].G()), comment = "" });
        Assert.Single(DocumentIds(await Search(reader, "کارمزد حواله پایا")));
    }
}
