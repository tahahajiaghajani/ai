using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>What the documents API tells people about things they cannot read: names behind upload errors, stored
/// answers after access is revoked, draft details, folder securables and the workspace of a shared library.</summary>
public class DisclosureTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<(HttpClient Admin, Guid Ws)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        return (admin, await Workspace(admin, key));
    }

    private async Task<(Guid Id, HttpClient Client)> Person(string username)
    {
        var id = await app.CreateUser(username);
        return (id, await app.Login(username));
    }

    private static async Task<Guid> ClosedFolder(HttpClient admin, Guid lib, string name)
    {
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name }))["id"].G();
        await BreakInheritance(admin, (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G());
        return folder;
    }

    [DbFact]
    public async Task UploadErrorsTellNothingAboutClosedFolders()
    {
        var (admin, ws) = await Setup("zipo");
        var lib = await Library(admin, ws, "archive");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("zipo_user");
        await Grant(admin, libSec, userId, Contribute);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        await UploadId(admin, lib, "دستورالعمل خزانه.txt", "دستورالعمل محرمانهٔ خزانه", secret);

        var zip = TestFiles.Zip(
            ("محرمانه/دستورالعمل خزانه.txt", TestFiles.Utf8("حدس")),
            ("محرمانه/حدس.txt", TestFiles.Utf8("حدس")),
            ("پوشه آزمون/نمونه.txt", TestFiles.Utf8("نمونه")));
        foreach (var query in new[] { "", "&replace=true" })
        {
            var items = (await (await UploadRaw(user, lib, "probe.zip", zip, path: "upload-zip", query: query)).Json()).AsArray();
            JsonNode Item(string name) => items.Single(i => i!["name"].S() == name)!;
            // an existing name and a made-up one get the same answer inside a folder the user may not add to
            Assert.Equal("error", Item("دستورالعمل خزانه.txt")["outcome"].S());
            Assert.Equal(Item("حدس.txt")["error"].S(), Item("دستورالعمل خزانه.txt")["error"].S());
            Assert.Contains(Item("نمونه.txt")["outcome"].S(), new[] { "created", "versioned" });
        }
    }

    [DbFact]
    public async Task ReadersGetTheFileDetailsOfTheVersionTheyRead()
    {
        var (admin, ws) = await Setup("meta");
        var lib = await Library(admin, ws, "forms", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("meta_reader");
        await Grant(admin, libSec, readerId, Read);
        var published = TestFiles.Utf8("نسخهٔ منتشرشده");
        var doc = (await Upload(admin, lib, "فرم.txt", published, query: "&publish=true"))["documentId"].G();
        (await NewVersion(admin, doc, "فرم.txt", TestFiles.Utf8("پیش‌نویس تازه با متنی بلندتر از نسخهٔ منتشرشده"))).EnsureSuccessStatusCode();

        var d = await reader.GetJson($"/api/documents/{doc}");
        Assert.Equal("1.0", d["versionLabel"].S());
        Assert.Equal(published.Length, d["size"]!.GetValue<long>());
        Assert.Equal(d["version"]!["createdAt"]!.ToJsonString(), d["updatedAt"]!.ToJsonString());
        var row = (await reader.GetJson($"/api/documents?libraryId={lib}"))["items"]![0]!;
        Assert.Equal(published.Length, row["size"]!.GetValue<long>());
        Assert.Equal(d["updatedAt"]!.ToJsonString(), row["updatedAt"]!.ToJsonString());
        Assert.Null(row["visibleSize"]);
        Assert.Equal(published.Length, (await reader.GetJson($"/api/libraries/{lib}"))["stats"]!["size"]!.GetValue<long>());
        // the editor sees the draft's
        Assert.NotEqual(published.Length, (await admin.GetJson($"/api/documents/{doc}"))["size"]!.GetValue<long>());
    }

    /// <summary>A reader of the published version filters and sorts the list on that version: the status, size and time
    /// of a newer draft are neither shown nor found by filters (the status box, a filter condition) or the sort order.</summary>
    [DbFact]
    public async Task ListFiltersAndSortsReadTheVersionTheReaderReads()
    {
        var (admin, ws) = await Setup("vfs");
        var lib = await Library(admin, ws, "vfs-circulars", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("vfs_reader");
        await Grant(admin, libSec, readerId, Read);
        // «الف» published small, «ب» published later and larger, then a far larger draft of «الف»
        var a = (await Upload(admin, lib, "الف.txt", TestFiles.Utf8(new string('ا', 100)), query: "&publish=true"))["documentId"].G();
        await Task.Delay(20);
        var b = (await Upload(admin, lib, "ب.txt", TestFiles.Utf8(new string('ب', 2_000)), query: "&publish=true"))["documentId"].G();
        var bPublishedAt = (await admin.GetJson($"/api/documents/{b}"))["updatedAt"].S();
        await Task.Delay(20);
        (await NewVersion(admin, a, "الف.txt", TestFiles.Utf8(new string('ج', 20_000)))).EnsureSuccessStatusCode();

        async Task<List<Guid>> Ids(HttpClient c, string query) =>
            (await c.GetJson($"/api/documents?libraryId={lib}{query}"))["items"]!.AsArray().Select(x => x!["id"].G()).ToList();
        static string Filter(string json) => "&filter=" + Uri.EscapeDataString(json);
        var drafts = Filter("""{"field":"status","op":"eq","value":"draft"}""");
        var large = Filter("""{"field":"size","op":"gt","value":10000}""");
        var changed = Filter($$"""{"field":"updatedAt","op":"gt","value":"{{bPublishedAt}}"}""");

        // the editor works on the draft
        Assert.Equal([a], await Ids(admin, "&status=draft"));
        Assert.Equal([a], await Ids(admin, drafts));
        Assert.Equal([a], await Ids(admin, large));
        Assert.Equal([a], await Ids(admin, changed));
        Assert.Equal([b, a], await Ids(admin, "&sort=size"));

        // the reader has two published documents, «الف» the smaller and older one, and no draft to find
        Assert.Empty(await Ids(reader, "&status=draft"));
        Assert.Equal(0, (await reader.GetJson($"/api/documents?libraryId={lib}&status=draft"))["total"]!.GetValue<long>());
        Assert.Equal([a, b], await Ids(reader, "&status=published"));
        Assert.Empty(await Ids(reader, drafts));
        Assert.Empty(await Ids(reader, large));
        Assert.Empty(await Ids(reader, changed));
        Assert.Equal([a, b], await Ids(reader, "&sort=size"));
        Assert.Equal([b, a], await Ids(reader, "&sort=size&desc=true"));
        Assert.Equal([b, a], await Ids(reader, "&sort=updatedAt&desc=true"));
        Assert.Equal([a, b], await Ids(reader, "&sort=status&desc=true")); // both published: the tie keeps the upload order
    }

    /// <summary>Row filters over status, size or time read the version the person reads too, in lists (SQL) and in the
    /// decisions on one document (memory): a newer draft neither hides the published version from a reader whose filter it
    /// meets, nor shows the document to a reader whose filter only the draft meets.</summary>
    [DbFact]
    public async Task RowFiltersReadTheVersionTheReaderReads()
    {
        var (admin, ws) = await Setup("vrf");
        var lib = await Library(admin, ws, "vrf-notices", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (publishedId, published) = await Person("vrf_published");
        var (draftsId, drafts) = await Person("vrf_drafts");
        await Grant(admin, libSec, publishedId, Read, rowFilter: JsonNode.Parse("""{"field":"status","op":"eq","value":"published"}"""));
        await Grant(admin, libSec, draftsId, Read, rowFilter: JsonNode.Parse("""{"field":"status","op":"eq","value":"draft"}"""));
        var doc = (await Upload(admin, lib, "اطلاعیه.txt", TestFiles.Utf8("نسخهٔ منتشرشده"), query: "&publish=true"))["documentId"].G();
        (await NewVersion(admin, doc, "اطلاعیه.txt", TestFiles.Utf8("پیش‌نویس تازه"))).EnsureSuccessStatusCode();

        // the reader of published documents keeps the published version: listed, opened, and downloaded (a decision in memory)
        var row = Assert.Single((await published.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray())!;
        Assert.Equal(("published", "1.0"), (row["status"].S(), row["versionLabel"].S()));
        var detail = await published.GetJson($"/api/documents/{doc}");
        Assert.Equal("1.0", detail["versionLabel"].S());
        Assert.Contains("export", detail["permissions"]!.AsArray().Select(p => p.S()));
        var file = await published.GetAsync($"/api/documents/{doc}/download");
        Assert.Equal(200, (int)file.StatusCode);
        Assert.Equal("نسخهٔ منتشرشده", await file.Content.ReadAsStringAsync());
        // and its history («مشاهدهٔ نسخه‌ها» is used on the version read, like reading and taking the file)
        Assert.Equal(["1.0"], (await published.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));

        // a filter only the draft meets shows nothing: the draft's existence is not told
        Assert.Empty((await drafts.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());
        Assert.Equal(404, (int)(await drafts.GetAsync($"/api/documents/{doc}")).StatusCode);
        Assert.Equal(404, (int)(await drafts.GetAsync($"/api/documents/{doc}/download")).StatusCode);
    }

    /// <summary>The list's search reads a document's summary only when it is of the version the person reads (as the
    /// document page shows it): words of the summary of a draft never published do not find the version published after it.</summary>
    [DbFact]
    public async Task SearchDoesNotReadTheSummaryOfADraftTheReaderNeverSaw()
    {
        var (admin, ws) = await Setup("vsum");
        var lib = await Library(admin, ws, "vsum-plans", new { versioning = "major_minor", aiEnabled = true, autoSummary = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("vsum_reader");
        await Grant(admin, libSec, readerId, Read);
        // a first draft, summarised
        app.Ai.Responder = req => req.JsonSchema is not null ? "{}"
            : req.Messages[0].Content.Contains("خلاصه‌نویس") ? "این پیش‌نویس طرح محرمانهٔ زعفران را شرح می‌دهد." : "پاسخ";
        Guid doc;
        try
        {
            doc = (await Upload(admin, lib, "طرح.txt", TestFiles.Utf8("پیش‌نویس نخست طرح")))["documentId"].G();
            await WaitJobs(app);
        }
        finally { app.Ai.Responder = null; }
        // a second draft while no chat model answers, then published: the summary is still the first draft's
        app.Ai.Available = false;
        try
        {
            (await NewVersion(admin, doc, "طرح.txt", TestFiles.Utf8("متن نهایی طرح"))).EnsureSuccessStatusCode();
            await WaitJobs(app);
        }
        finally { app.Ai.Available = true; }
        await admin.PostJson($"/api/documents/{doc}/submit", new { versionId = await CurrentVersion(admin, doc) });
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.Contains("زعفران", await c.ExecuteScalarAsync<string>("select summary from docs.documents where id = @doc", new { doc }));

        async Task<List<Guid>> Found(string q) =>
            (await reader.GetJson($"/api/documents?libraryId={lib}&q={Uri.EscapeDataString(q)}"))["items"]!.AsArray().Select(x => x!["id"].G()).ToList();
        Assert.Equal([doc], await Found("نهایی"));
        Assert.Equal([doc], await Found("طرح"));
        Assert.Empty(await Found("زعفران"));
    }

    /// <summary>The list's search keeps finding a document by its own words (title, tags) for people who read another
    /// version than the one its summary is of, also when the summary repeats them: an editor reading a newer draft, and
    /// everyone once a newer version is published (summaries are made on request, so it stays of the first version).
    /// The summary's other words find it only for those who read the summarised version.</summary>
    [DbFact]
    public async Task SearchFindsTheDocumentsOwnWordsWhateverVersionTheSummaryIsOf()
    {
        var (admin, ws) = await Setup("vown");
        var lib = await Library(admin, ws, "vown-contracts", new { versioning = "major_minor", aiEnabled = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("vown_reader");
        await Grant(admin, libSec, readerId, Read);
        var doc = (await Upload(admin, lib, "a.txt", TestFiles.Utf8("متن نخست"), query: "&publish=true",
            fields: new() { ["title"] = "قرارداد اجاره", ["tags"] = "ونک" }))["documentId"].G();
        await WaitJobs(app);
        app.Ai.Responder = req => req.Messages[0].Content.Contains("خلاصه‌نویس") ? "این سند قرارداد اجارهٔ شعبهٔ ونک است." : "پاسخ";
        try
        {
            await admin.PostJson($"/api/documents/{doc}/summarize", new { });
            await WaitJobs(app);
        }
        finally { app.Ai.Responder = null; }
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.Contains("شعبهٔ ونک", await c.ExecuteScalarAsync<string>("select summary from docs.documents where id = @doc", new { doc }));

        async Task<string> Found(HttpClient c)
        {
            var found = new List<string>();
            foreach (var q in new[] { "اجاره", "ونک", "شعبه" }) // a title word, a tag, a word only the summary has
                if ((await c.GetJson($"/api/documents?libraryId={lib}&q={Uri.EscapeDataString(q)}"))["items"]!.AsArray().Any(x => x!["id"].G() == doc))
                    found.Add(q);
            return string.Join(" ", found);
        }
        // the summary is of the version both read
        Assert.Equal("اجاره ونک شعبه", await Found(admin));
        Assert.Equal("اجاره ونک شعبه", await Found(reader));

        // a newer draft: the editor reads it, the reader still the summarised version
        (await NewVersion(admin, doc, "a.txt", TestFiles.Utf8("متن دوم"))).EnsureSuccessStatusCode();
        await WaitJobs(app);
        Assert.Equal("اجاره ونک", await Found(admin));
        Assert.Equal("اجاره ونک شعبه", await Found(reader));

        // the draft is published: nobody reads the summarised version any more
        await admin.PostJson($"/api/documents/{doc}/submit", new { versionId = await CurrentVersion(admin, doc) });
        Assert.Equal("اجاره ونک", await Found(reader));
        Assert.Equal("اجاره ونک", await Found(admin));
    }

    /// <summary>The recycle bin lists a deleted document with the size of the version the person read, not its draft's.</summary>
    [DbFact]
    public async Task TheRecycleBinShowsTheSizeOfTheVersionThePersonRead()
    {
        var (admin, ws) = await Setup("vbin");
        var lib = await Library(admin, ws, "vbin-forms", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (clerkId, clerk) = await Person("vbin_clerk");
        // reads and deletes, but neither edits nor approves: the published version is the one the clerk reads
        var level = (await admin.PostJson("/api/permission-levels", new { code = "vbin_delete", name = "خواندن و حذف (آزمون)", permissions = new[] { "browse", "view", "delete" } }))["id"].G();
        await Grant(admin, libSec, clerkId, level);
        var published = TestFiles.Utf8("فرم قدیمی");
        var doc = (await Upload(admin, lib, "فرم.txt", published, query: "&publish=true"))["documentId"].G();
        (await NewVersion(admin, doc, "فرم.txt", TestFiles.Utf8(new string('ب', 5_000)))).EnsureSuccessStatusCode();
        Assert.Equal(published.Length, (await clerk.GetJson($"/api/documents/{doc}"))["size"]!.GetValue<long>());
        (await clerk.DeleteAsync($"/api/documents/{doc}")).EnsureSuccessStatusCode();

        var entry = (await clerk.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray().Single(x => x!["id"].G() == doc)!;
        Assert.Equal(published.Length, entry["size"]!.GetValue<long>());
        Assert.Equal(10_000, (await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray().Single(x => x!["id"].G() == doc)!["size"]!.GetValue<long>());
    }

    [DbFact]
    public async Task FolderSecurablesOnlyForThoseWhoMayShareTheFolder()
    {
        var (admin, ws) = await Setup("fsec");
        var lib = await Library(admin, ws, "files");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("fsec_reader");
        await Grant(admin, libSec, readerId, Read);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        var open = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "عمومی" }))["id"].G();
        var openSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{open}/securable", new { }))["securableId"].G();

        Assert.Equal(404, (int)(await reader.PostAsJsonAsync($"/api/libraries/{lib}/folders/{secret}/securable", new { })).StatusCode);
        Assert.Equal(403, (int)(await reader.PostAsJsonAsync($"/api/libraries/{lib}/folders/{open}/securable", new { })).StatusCode);
        Assert.Equal(openSec, (await admin.PostJson($"/api/libraries/{lib}/folders/{open}/securable", new { }))["securableId"].G());
    }

    [DbFact]
    public async Task ALibrarySharedOnItsOwnNamesNoWorkspaceThePersonCannotOpen()
    {
        var (admin, ws) = await Setup("shr");
        var lib = await Library(admin, ws, "rules");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("shr_user");
        await Grant(admin, libSec, userId, Read);

        Assert.Equal(404, (int)(await user.GetAsync($"/api/workspaces/{ws}")).StatusCode);
        Assert.Null((await user.GetJson($"/api/libraries/{lib}"))["workspace"]);
        // the list of every library the person may open (the «اسناد» page) has it, without the workspace
        var mine = (await user.GetJson("/api/libraries")).AsArray().Single(x => x!["id"].G() == lib)!;
        Assert.Null(mine["workspace"]);
        Assert.Equal(ws, (await admin.GetJson($"/api/libraries/{lib}"))["workspace"]!["id"].G());
        Assert.Equal(ws, (await admin.GetJson("/api/libraries")).AsArray().Single(x => x!["id"].G() == lib)!["workspace"]!["id"].G());
    }

    [DbFact]
    public async Task StoredAnswersDropWhatThePersonCanNoLongerRead()
    {
        var (admin, ws) = await Setup("conv");
        var lib = await Library(admin, ws, "circulars", new { aiEnabled = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("conv_reader");
        await Grant(admin, libSec, readerId, Read);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        var rates = await UploadId(admin, lib, "بخشنامه نرخ سود.txt", "ماده ۱ - نرخ سود سپرده کوتاه مدت عادی پنج درصد در سال است.");
        await UploadId(admin, lib, "اطلاعیه سپرده.txt", "نرخ سود سپرده بلندمدت یک ساله بیست درصد است و ماهانه پرداخت می‌شود.");
        await WaitJobs(app);

        // without a model the answer is the passages' excerpts (search mode), then a model answers a second question
        app.Ai.Available = false;
        JsonNode first;
        try { first = Final(await Sse(reader, "/api/rag/ask", new { question = "نرخ سود سپرده کوتاه مدت عادی چند درصد است؟", workspaceId = ws })); }
        finally { app.Ai.Available = true; }
        Assert.Equal("search", first["mode"].S());
        var conv = first["conversationId"].G();
        app.Ai.Responder = _ => "نرخ سود سپرده کوتاه مدت عادی پنج درصد است [1].";
        Assert.Equal("ai", Final(await Sse(reader, "/api/rag/ask", new { question = "سود سپرده کوتاه مدت عادی چقدر است؟", conversationId = conv }))["mode"].S());
        app.Ai.Responder = null;
        var before = (await reader.GetJson($"/api/rag/conversations/{conv}"))["messages"]!.AsArray();
        Assert.Contains("پنج درصد", before[1]!["content"].S());
        Assert.Contains("پنج درصد", before[3]!["content"].S());

        // the circular moves into a folder the reader cannot open
        await admin.PostJson($"/api/documents/{rates}/move", new { folderId = secret });
        var after = (await reader.GetJson($"/api/rag/conversations/{conv}"))["messages"]!.AsArray();
        var search = after[1]!;
        Assert.True(search["hiddenCitations"]!.GetValue<int>() >= 1);
        Assert.DoesNotContain("پنج درصد", search["content"].S());
        Assert.DoesNotContain("بخشنامه نرخ سود", search["content"].S());
        Assert.All(search["citations"]!.AsArray(), c => Assert.NotEqual(rates, c!["documentId"].G()));
        var answer = after[3]!;
        Assert.DoesNotContain("پنج درصد", answer["content"].S());
        Assert.True(answer["contentHidden"]!.GetValue<bool>());
        Assert.Null(answer["passages"]);
        Assert.Contains("پنج درصد", (await admin.GetJson($"/api/documents/{rates}/content"))["chunks"]![0]!["content"].S());

        // a follow-up does not hand the hidden text back to the model either
        var n = app.Ai.Requests.Count;
        app.Ai.Responder = _ => "نرخ سپرده بلندمدت بیست درصد است [1].";
        Final(await Sse(reader, "/api/rag/ask", new { question = "و سود سپرده بلندمدت یک ساله؟", conversationId = conv }));
        app.Ai.Responder = null;
        Assert.True(app.Ai.Requests.Count > n);
        Assert.All(app.Ai.Requests.Skip(n), r => Assert.DoesNotContain(r.Messages, m => m.Content.Contains("پنج درصد")));
    }
}
