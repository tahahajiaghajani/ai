using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>
/// Governance of AI over documents: a new library starts with its AI off; holders of «مدیریت دسترسی» turn it on after
/// an access review, may turn it off for people, groups, units or roles, and classify the library. Confidential and
/// secret libraries never reach a model (answers, summaries, embeddings, reranking), while plain search still finds
/// their documents for their readers.
/// </summary>
public class AiGovernanceTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Housing = "ماده ۷- سقف تسهیلات خرید مسکن کارکنان دو میلیارد ریال است و بازپرداخت آن در یکصد و بیست قسط انجام می‌شود.";
    private const string HousingTwo = "تبصره - سقف تسهیلات خرید مسکن کارکنان قراردادی یک میلیارد ریال است.";
    private const string Secret = "ماده ۳- سقف تسهیلات خرید مسکن مدیران در طرح سیمرغ پنج میلیارد ریال است.";
    private const string Question = "سقف تسهیلات خرید مسکن چقدر است؟";

    private async Task<(HttpClient Admin, Guid Ws)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        return (admin, await Workspace(admin, key));
    }

    private static async Task<Guid> SecurableOf(HttpClient c, Guid lib) => (await c.GetJson($"/api/libraries/{lib}"))["securableId"].G();

    private static async Task<JsonObject> SettingsOf(HttpClient c, Guid lib) => (await c.GetJson($"/api/libraries/{lib}"))["settings"]!.AsObject();

    private static Task<HttpResponseMessage> Save(HttpClient c, Guid lib, JsonObject settings) =>
        c.PutAsJsonAsync($"/api/libraries/{lib}", new { settings });

    private static List<Guid> Sources(JsonNode final) => final["sources"]!.AsArray().Select(s => s!["documentId"].G()).ToList();

    private Task<string?> AuditDetails(string action, Guid lib) =>
        app.Database.Db.Scalar<string?>("select details::text from core.audit_log where action = @action and object_id = @id order by id desc limit 1",
            new { action, id = lib.ToString() });

    [DbFact]
    public async Task ANewLibraryStartsWithItsAiOff()
    {
        var (admin, ws) = await Setup("gov_new");
        var lib = await Library(admin, ws, "gov-new-docs");
        var json = await admin.GetJson($"/api/libraries/{lib}");
        Assert.False(json["settings"]!["aiEnabled"]!.GetValue<bool>());
        Assert.Equal("internal", json["settings"]!["sensitivity"].S());
        Assert.Equal("هوش مصنوعی این کتابخانه خاموش است.", json["aiOff"].S());
        var doc = await UploadId(admin, lib, "مسکن.txt", Housing);
        await WaitJobs(app);
        app.Ai.Responder = _ => "پاسخ از منبع [1].";
        try
        {
            var before = app.Ai.Requests.Count;
            var answer = Final(await Sse(admin, "/api/rag/ask", new { question = Question, workspaceId = ws }));
            Assert.Equal("not_found", answer["mode"].S());
            Assert.Equal(before, app.Ai.Requests.Count);
            var ask = await admin.PostAsJsonAsync("/api/rag/ask", new { question = "سقف؟", documentId = doc });
            Assert.Equal(400, (int)ask.StatusCode);
            Assert.Contains("خاموش", await ask.Content.ReadAsStringAsync());
            Assert.Equal(400, (int)(await admin.PostAsJsonAsync($"/api/documents/{doc}/summarize", new { })).StatusCode);
            Assert.Equal("هوش مصنوعی این کتابخانه خاموش است.", (await admin.GetJson($"/api/documents/{doc}"))["library"]!["aiOff"].S());
            // searching is not AI: the document is still found
            Assert.Contains(doc, DocumentIds(await Search(admin, "سقف تسهیلات خرید مسکن", $"&workspaceId={ws}")));
            // automatic summaries need the AI on
            var refused = await admin.PostAsJsonAsync("/api/libraries", new { workspaceId = ws, key = "gov-new-auto", name = "خلاصه‌ها", settings = new { autoSummary = true } });
            Assert.Equal(422, (int)refused.StatusCode);
            Assert.Contains("autoSummary", await refused.Content.ReadAsStringAsync());
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task TurningAiOnNeedsManagePermissionsAndAnAccessReview()
    {
        var (admin, ws) = await Setup("gov_on");
        var lib = await Library(admin, ws, "gov-on-docs");
        var libSec = await SecurableOf(admin, lib);
        var editorId = await app.CreateUser("gov_on_editor");
        await Grant(admin, libSec, editorId, Edit); // «ویرایش»: designs the library, without «مدیریت دسترسی»
        var editor = await app.Login("gov_on_editor");

        var settings = await SettingsOf(editor, lib);
        Assert.False(settings.ContainsKey("aiExcluded")); // the exclusions are shown to those who manage permissions
        settings["contentApproval"] = true;
        (await Save(editor, lib, settings)).EnsureSuccessStatusCode(); // the library's behaviour, not its AI
        settings["aiEnabled"] = true;
        var refused = await Save(editor, lib, settings);
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Contains("مدیریت دسترسی", await refused.Content.ReadAsStringAsync());
        settings["aiEnabled"] = false;
        settings["sensitivity"] = "secret";
        Assert.Equal(403, (int)(await Save(editor, lib, settings)).StatusCode);
        Assert.Equal(403, (int)(await editor.GetAsync($"/api/libraries/{lib}/ai-review")).StatusCode);

        // the review: who reads the library and so would get answers drawn from it
        await admin.PostJson($"/api/securables/{libSec}/permissions", new { principalType = "everyone", permissionLevelId = Read });
        var review = await admin.GetJson($"/api/libraries/{lib}/ai-review");
        var everyone = review["grants"]!.AsArray().Single(g => g!["principalType"].S() == "everyone")!;
        Assert.True(everyone["large"]!.GetValue<bool>());
        Assert.True(everyone["ai"]!.GetValue<bool>());
        Assert.Equal(review["activeUsers"]!.GetValue<int>(), everyone["people"]!.GetValue<int>());
        var editorGrant = review["grants"]!.AsArray().Single(g => g!["principalType"].S() == "user" && g["principalId"].G() == editorId)!;
        Assert.Equal(1, editorGrant["people"]!.GetValue<int>());
        Assert.False(editorGrant["large"]!.GetValue<bool>());
        Assert.Contains(review["warnings"]!.AsArray(), w => w.S().Contains("همهٔ کاربران"));

        // turned on by the administrator: audited with what the review found
        var current = await SettingsOf(admin, lib);
        Assert.Empty(current["aiExcluded"]!.AsArray());
        current["aiEnabled"] = true;
        (await Save(admin, lib, current)).EnsureSuccessStatusCode();
        Assert.Contains("همهٔ کاربران", await AuditDetails("documents.library_ai_enabled", lib));
        Assert.Null((await admin.GetJson($"/api/libraries/{lib}"))["aiOff"]);

        // the editor's later saves keep it as it is (they never send the exclusions)
        settings = await SettingsOf(editor, lib);
        Assert.True(settings["aiEnabled"]!.GetValue<bool>());
        settings["requireCheckout"] = true;
        (await Save(editor, lib, settings)).EnsureSuccessStatusCode();
        Assert.True((await SettingsOf(admin, lib))["aiEnabled"]!.GetValue<bool>());
        settings["aiEnabled"] = false;
        Assert.Equal(403, (int)(await Save(editor, lib, settings)).StatusCode);

        // turned off again: audited too
        current = await SettingsOf(admin, lib);
        current["aiEnabled"] = false;
        (await Save(admin, lib, current)).EnsureSuccessStatusCode();
        Assert.NotNull(await AuditDetails("documents.library_ai_disabled", lib));
    }

    [DbFact]
    public async Task TheAiOfALibraryCanBeOffForSomePeople()
    {
        var (admin, ws) = await Setup("gov_ex");
        var lib = await Library(admin, ws, "gov-ex-docs", new { aiEnabled = true });
        var libSec = await SecurableOf(admin, lib);
        var doc = await UploadId(admin, lib, "مسکن.txt", Housing);
        var aliceId = await app.CreateUser("gov_ex_alice");
        var bobId = await app.CreateUser("gov_ex_bob");
        await Grant(admin, libSec, aliceId, Read);
        await Grant(admin, libSec, bobId, Read);
        var group = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.groups (id, name) values (@group, 'کارآموزان gov_ex')", new { group });
        await app.Database.Db.Exec("insert into iam.group_members (group_id, user_id) values (@group, @bobId)", new { group, bobId });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();

        var settings = await SettingsOf(admin, lib);
        settings["aiExcluded"] = new JsonArray(new JsonObject { ["type"] = "group", ["id"] = group, ["name"] = "نام دلخواه" });
        (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
        var saved = Assert.Single((await SettingsOf(admin, lib))["aiExcluded"]!.AsArray())!;
        Assert.Equal("کارآموزان gov_ex", saved["name"].S()); // named by the server
        await WaitJobs(app);

        app.Ai.Responder = _ => "پاسخ از منبع [1].";
        try
        {
            var alice = await app.Login("gov_ex_alice");
            var bob = await app.Login("gov_ex_bob");
            Assert.Contains(doc, Sources(Final(await Sse(alice, "/api/rag/ask", new { question = Question, workspaceId = ws }))));
            Assert.DoesNotContain(doc, Sources(Final(await Sse(bob, "/api/rag/ask", new { question = Question, workspaceId = ws }))));
            var ask = await bob.PostAsJsonAsync("/api/rag/ask", new { question = "سقف؟", documentId = doc });
            Assert.Equal(400, (int)ask.StatusCode);
            Assert.Equal("هوش مصنوعی این کتابخانه برای شما خاموش است.", (await bob.GetJson($"/api/documents/{doc}"))["library"]!["aiOff"].S());
            Assert.Null((await alice.GetJson($"/api/documents/{doc}"))["library"]!["aiOff"]);
            Assert.Contains(doc, DocumentIds(await Search(bob, "سقف تسهیلات خرید مسکن", $"&workspaceId={ws}"))); // searching is not AI
            Assert.False((await bob.GetJson($"/api/libraries/{lib}"))["settings"]!.AsObject().ContainsKey("aiExcluded"));

            // a person, a unit or a role can be named too; what does not exist is refused
            settings = await SettingsOf(admin, lib);
            settings["aiExcluded"]!.AsArray().Add(new JsonObject { ["type"] = "user", ["id"] = aliceId });
            (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
            Assert.DoesNotContain(doc, Sources(Final(await Sse(alice, "/api/rag/ask", new { question = Question, workspaceId = ws }))));
            settings["aiExcluded"]!.AsArray().Add(new JsonObject { ["type"] = "group", ["id"] = Guid.NewGuid() });
            var unknown = await Save(admin, lib, settings);
            Assert.Equal(422, (int)unknown.StatusCode);
            Assert.Contains("aiExcluded", await unknown.Content.ReadAsStringAsync());
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task ConfidentialAndSecretLibrariesNeverReachAModel()
    {
        var (admin, ws) = await Setup("gov_sec");
        var open = await Library(admin, ws, "gov-sec-open", new { aiEnabled = true });
        var secret = await Library(admin, ws, "gov-sec-secret", new { sensitivity = "secret" });
        var bad = await admin.PostAsJsonAsync("/api/libraries", new { workspaceId = ws, key = "gov-sec-bad", name = "ناممکن", settings = new { sensitivity = "confidential", aiEnabled = true } });
        Assert.Equal(422, (int)bad.StatusCode);
        Assert.Contains("محرمانه", await bad.Content.ReadAsStringAsync());
        Assert.Equal("secret", await app.Database.Db.Scalar<string>("select sensitivity from iam.securables where id = @s", new { s = await SecurableOf(admin, secret) }));

        var shared = await UploadId(admin, open, "مسکن.txt", Housing);
        var sharedTwo = await UploadId(admin, open, "مسکن-قراردادی.txt", HousingTwo);
        var hidden = await UploadId(admin, secret, "طرح سیمرغ.txt", Secret);
        await WaitJobs(app);
        var hiddenVersion = await CurrentVersion(admin, hidden);
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from docs.chunks where document_id = @hidden and embedding is not null", new { hidden }));
            Assert.True(await c.ExecuteScalarAsync<long>("select count(*) from docs.chunks where document_id = @shared and embedding is not null", new { shared }) > 0);
        }
        // the sweep that embeds what was missed leaves it alone too
        using (var scope = app.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<EmbedSweepJob>().Sweep();
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind = 'docs.embed' and payload->>'versionId' = @v",
            new { v = hiddenVersion.ToString() }));
        Assert.DoesNotContain(app.Ai.Embedded, t => t.Contains("سیمرغ"));

        app.Ai.Responder = _ => "پاسخ از منبع [1].";
        app.Ai.RerankEnabled = true;
        try
        {
            // answers: the secret library's passages never go to the model, even for a system administrator
            var before = app.Ai.Requests.Count;
            var answer = Final(await Sse(admin, "/api/rag/ask", new { question = Question, workspaceId = ws }));
            Assert.Contains(shared, Sources(answer));
            Assert.DoesNotContain(hidden, Sources(answer));
            Assert.All(app.Ai.Requests.Skip(before), r => Assert.DoesNotContain("سیمرغ", string.Join(" ", r.Messages.Select(m => m.Content))));
            Assert.DoesNotContain(app.Ai.Reranked, t => t.Contains("سیمرغ"));

            // plain search finds it for its readers, ranked without the reranker ever seeing it
            app.Ai.Reranked.Clear();
            var search = await Search(admin, "سقف تسهیلات خرید مسکن سیمرغ", $"&workspaceId={ws}");
            Assert.Contains(hidden, DocumentIds(search));
            Assert.Contains(shared, DocumentIds(search));
            Assert.True(search["reranked"]!.GetValue<bool>());
            Assert.Contains(app.Ai.Reranked, t => t.Contains("قراردادی"));
            Assert.DoesNotContain(app.Ai.Reranked, t => t.Contains("سیمرغ"));

            // no question about the document, no summary — not even one already waiting in the queue
            Assert.Equal(400, (int)(await admin.PostAsJsonAsync("/api/rag/ask", new { question = "سقف؟", documentId = hidden })).StatusCode);
            var summarize = await admin.PostAsJsonAsync($"/api/documents/{hidden}/summarize", new { });
            Assert.Equal(400, (int)summarize.StatusCode);
            Assert.Contains("سری", await summarize.Content.ReadAsStringAsync());
            before = app.Ai.Requests.Count;
            await app.Database.Db.Exec("""
                insert into core.jobs (id, lane, kind, payload, priority) values (gen_random_uuid(), 'ai', 'docs.summarize', jsonb_build_object('documentId', @hidden, 'force', true), 0)
                """, new { hidden });
            await WaitJobs(app);
            Assert.Equal(before, app.Ai.Requests.Count);
            Assert.Null((await admin.GetJson($"/api/documents/{hidden}"))["summary"]);
        }
        finally
        {
            app.Ai.Responder = null;
            app.Ai.RerankEnabled = false;
        }
    }

    [DbFact]
    public async Task ClassifyingALibraryTurnsItsAiOffAndLabelsItsSecurables()
    {
        var (admin, ws) = await Setup("gov_cls");
        var lib = await Library(admin, ws, "gov-cls-docs", new { aiEnabled = true, autoSummary = true });
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "قراردادها" }))["id"].G();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        var earlier = await UploadId(admin, lib, "قرارداد.txt", "قرارداد خرید تجهیزات شعبهٔ مرکزی");
        await WaitJobs(app);
        JsonNode? Found(JsonNode search) => search["results"]!.AsArray().FirstOrDefault(r => r!["documentId"].G() == earlier);
        Assert.NotNull(Found(await Search(admin, "قرارداد خرید تجهیزات", $"&workspaceId={ws}"))!["ranks"]!["vector"]); // embedded while internal
        var settings = await SettingsOf(admin, lib);
        settings["sensitivity"] = "confidential";
        var refused = await Save(admin, lib, settings);
        Assert.Equal(422, (int)refused.StatusCode); // the AI is on: it is turned off with the classification
        settings["aiEnabled"] = false;
        settings["autoSummary"] = false;
        (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
        var details = await AuditDetails("documents.library_classified", lib);
        Assert.Contains("confidential", details);
        Assert.Contains("internal", details);
        Assert.NotNull(await AuditDetails("documents.library_ai_disabled", lib));
        Assert.Equal("confidential", await app.Database.Db.Scalar<string>("select sensitivity from iam.securables where id = @s", new { s = await SecurableOf(admin, lib) }));
        Assert.Equal("confidential", await app.Database.Db.Scalar<string>("select sensitivity from iam.securables where id = @folderSec", new { folderSec }));
        Assert.Equal("اسناد کتابخانه‌های محرمانه و سری به هوش مصنوعی داده نمی‌شوند.", (await admin.GetJson($"/api/libraries/{lib}"))["aiOff"].S());
        // still found, by full text only: the vectors made before it was classified are not used
        var found = Found(await Search(admin, "قرارداد خرید تجهیزات", $"&workspaceId={ws}"));
        Assert.NotNull(found);
        Assert.Null(found!["ranks"]!["vector"]);

        // a folder or document given its own permissions later is labelled as its library
        var doc = await UploadId(admin, lib, "قرارداد-۲.txt", "قرارداد نگهداری تجهیزات شعبه");
        var docSec = (await admin.PostJson($"/api/documents/{doc}/securable", new { }))["securableId"].G();
        Assert.Equal("confidential", await app.Database.Db.Scalar<string>("select sensitivity from iam.securables where id = @docSec", new { docSec }));
        var invalid = await SettingsOf(admin, lib);
        invalid["sensitivity"] = "top";
        Assert.Equal(422, (int)(await Save(admin, lib, invalid)).StatusCode);
        invalid["sensitivity"] = "internal";
        invalid["aiExcluded"] = "همه";
        var malformed = await Save(admin, lib, invalid);
        Assert.Equal(422, (int)malformed.StatusCode); // a value of the wrong type never resets the settings to the defaults
        Assert.Equal("confidential", (await SettingsOf(admin, lib))["sensitivity"].S());
        await WaitJobs(app);
    }

    /// <summary>
    /// The AI switch covers every model a library's documents could reach, not only answers and summaries: while it is
    /// off (a new library) its documents are not embedded and plain search ranks them by full text and trigrams, without
    /// vectors or the reranker; turned on, they are embedded and searched semantically; for the people it is off for, and
    /// once it is off again (the vectors made meanwhile are kept, unused), searching it uses neither.
    /// </summary>
    [DbFact]
    public async Task ALibraryWhoseAiIsNotOpenIsSearchedWithoutAModel()
    {
        var (admin, ws) = await Setup("gov_srch");
        var lib = await Library(admin, ws, "gov-srch-docs");
        var readerId = await app.CreateUser("gov_srch_reader");
        await Grant(admin, await SecurableOf(admin, lib), readerId, Read);
        var reader = await app.Login("gov_srch_reader");
        var docs = new[]
        {
            await UploadId(admin, lib, "وام اضطراری.txt", "ماده ۲- سقف وام اضطراری کارکنان شعب مرزی سیصد میلیون ریال است."),
            await UploadId(admin, lib, "وام اضطراری-۲.txt", "تبصره - وام اضطراری کارکنان شعب مرزی در سی و شش قسط بازپرداخت می‌شود."),
        };
        await WaitJobs(app);
        const string query = "وام اضطراری کارکنان شعب مرزی";
        Task<long> Embedded() => app.Database.Db.Scalar<long>("""
            select count(*) from docs.chunks c join docs.documents d on d.id = c.document_id where d.library_id = @lib and c.embedding is not null
            """, new { lib });
        async Task<JsonNode> Found(HttpClient c)
        {
            var search = await Search(c, query, $"&workspaceId={ws}");
            Assert.Equal(docs.Order(), DocumentIds(search).Order());
            return search;
        }
        static bool UsedVectors(JsonNode search) => search["results"]!.AsArray().Any(r => r!["ranks"]!["vector"] is not null);
        bool Reranked() => app.Ai.Reranked.Any(t => t.Contains("مرزی", StringComparison.Ordinal));

        // off: never given to the embedding model, not even by the sweep that embeds what was missed
        Assert.Equal(0, await Embedded());
        Assert.DoesNotContain(app.Ai.Embedded, t => t.Contains("مرزی", StringComparison.Ordinal));
        using (var scope = app.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<EmbedSweepJob>().Sweep();
        await WaitJobs(app);
        Assert.Equal(0, await Embedded());
        app.Ai.RerankEnabled = true;
        try
        {
            app.Ai.Reranked.Clear();
            var off = await Found(admin);
            Assert.False(off["reranked"]!.GetValue<bool>());
            Assert.False(UsedVectors(off));
            Assert.False(Reranked());

            // on: embedded (queued when it is turned on), searched with vectors and the reranker
            var settings = await SettingsOf(admin, lib);
            settings["aiEnabled"] = true;
            (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
            await WaitJobs(app);
            Assert.True(await Embedded() > 0);
            var on = await Found(reader);
            Assert.True(on["reranked"]!.GetValue<bool>());
            Assert.True(UsedVectors(on));
            Assert.True(Reranked());

            // off for the reader: their searches of it go without vectors and the reranker, the others' as before
            settings["aiExcluded"] = new JsonArray(new JsonObject { ["type"] = "user", ["id"] = readerId });
            (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
            app.Ai.Reranked.Clear();
            var excluded = await Found(reader);
            Assert.False(excluded["reranked"]!.GetValue<bool>());
            Assert.False(UsedVectors(excluded));
            Assert.False(Reranked());
            Assert.True((await Found(admin))["reranked"]!.GetValue<bool>());

            // off again: the vectors are kept but not used
            settings["aiEnabled"] = false;
            (await Save(admin, lib, settings)).EnsureSuccessStatusCode();
            app.Ai.Reranked.Clear();
            var again = await Found(admin);
            Assert.False(again["reranked"]!.GetValue<bool>());
            Assert.False(UsedVectors(again));
            Assert.False(Reranked());
            Assert.True(await Embedded() > 0);
        }
        finally { app.Ai.RerankEnabled = false; }
    }

    /// <summary>A report's narrative over documents is rewritten by a model only when the documents a model may be given
    /// make the same facts: names, tags and counts of a secret library's documents, or of a library whose AI is off, never
    /// reach it (the plain text of the facts is still shown to their reader).</summary>
    [DbFact]
    public async Task AReportNarrativeNeverGivesAModelDocumentsOfALibraryWhoseAiIsNotOpen()
    {
        var (admin, ws) = await Setup("gov_rpt");
        var open = await Library(admin, ws, "gov-rpt-open", new { aiEnabled = true });
        var secret = await Library(admin, ws, "gov-rpt-secret", new { sensitivity = "secret" });
        var off = await Library(admin, ws, "gov-rpt-off");
        await UploadId(admin, open, "آیین‌نامه مسکن.txt", Housing);
        // the largest of their report, so the facts name them
        await UploadId(admin, secret, "طرح ادغام با بانک آینده.txt", string.Join("\n", Enumerable.Repeat(Secret, 20)));
        await UploadId(admin, off, "فهرست حقوق مدیران.txt", string.Join("\n", Enumerable.Repeat(HousingTwo, 20)));
        await WaitJobs(app);
        object Spec(params Guid[] libraries) => new
        {
            spec = new
            {
                dataset = "documents", dimensions = new[] { new { field = "name" } }, measures = new[] { new { agg = "sum", field = "sizeMb" } },
                filters = new { field = "library", op = "in", value = libraries },
            },
        };
        List<string> Sent(int before) => app.Ai.Requests.Skip(before).SelectMany(r => r.Messages).Select(m => m.Content).ToList();

        app.Ai.Responder = _ => "بیشتر اسناد این گزارش آیین‌نامه‌اند.";
        try
        {
            foreach (var (lib, name) in new[] { (secret, "طرح ادغام با بانک آینده"), (off, "فهرست حقوق مدیران") })
            {
                var before = app.Ai.Requests.Count;
                var narrative = await admin.PostJson("/api/reports/narrative", Spec(open, lib));
                Assert.False(narrative["polished"]!.GetValue<bool>());
                Assert.Contains("هوش مصنوعی آن‌ها برای شما باز نیست", narrative["note"].S());
                Assert.Contains(name, narrative["text"].S()); // its reader still reads the facts
                Assert.DoesNotContain(Sent(before), t => t.Contains(name, StringComparison.Ordinal));
                Assert.Equal(before, app.Ai.Requests.Count);
            }

            // the documents of a library whose AI is open go to the model as before
            var start = app.Ai.Requests.Count;
            var polished = await admin.PostJson("/api/reports/narrative", Spec(open));
            Assert.True(polished["polished"]!.GetValue<bool>(), polished.ToJsonString());
            Assert.Contains(Sent(start), t => t.Contains("آیین‌نامه مسکن", StringComparison.Ordinal));
        }
        finally { app.Ai.Responder = null; }
    }
}
