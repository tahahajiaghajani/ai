using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Ai;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

public class RagTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Loan = "ماده ۵- سقف تسهیلات قرض‌الحسنهٔ ازدواج برای هر یک از زوجین سیصد میلیون ریال است.\n\nتبصره - بازپرداخت در شصت قسط ماهانه انجام می‌شود.";
    private const string Guarantee = "ماده ۱- صدور ضمانت‌نامهٔ بانکی منوط به ارائهٔ وثیقهٔ ملکی یا سپردهٔ نقدی است.";

    private async Task<(HttpClient Admin, Guid Ws, Guid Lib, Guid LibSec)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        var ws = await Workspace(admin, key);
        var lib = await Library(admin, ws, key + "-docs", new { aiEnabled = true });
        return (admin, ws, lib, (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G());
    }

    private async Task<(Guid Id, HttpClient Client)> Reader(HttpClient admin, Guid libSec, string username)
    {
        var id = await app.CreateUser(username);
        await Grant(admin, libSec, id, Read);
        return (id, await app.Login(username));
    }

    private static string Text(List<JsonNode> events) => string.Concat(events.Where(e => e["type"].S() == "delta").Select(e => e["text"].S()));

    [DbFact]
    public async Task AskStreamsAnAnswerWithValidatedCitations()
    {
        var (admin, ws, lib, libSec) = await Setup("ask");
        var loan = await UploadId(admin, lib, "آیین‌نامهٔ وام ازدواج.txt", Loan);
        await UploadId(admin, lib, "ضمانت‌نامه.txt", Guarantee);
        var (_, reader) = await Reader(admin, libSec, "ask_reader");
        await WaitJobs(app);

        app.Ai.Responder = req => req.JsonSchema is not null ? "{}" :
            "سقف تسهیلات ازدواج برای هر یک از زوجین سیصد میلیون ریال است [۱] و بازپرداخت آن شصت قسط است [1][7].";
        var before = app.Ai.Requests.Count;
        var events = await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws });

        Assert.Contains(events, e => e["type"].S() == "queue");
        Assert.Contains("سیصد میلیون", Text(events));
        var final = Final(events);
        Assert.Equal("ai", final["mode"].S());
        var citations = final["citations"]!.AsArray();
        var cite = Assert.Single(citations)!;
        Assert.Equal(1, cite["n"]!.GetValue<int>());
        Assert.Equal(loan, cite["documentId"].G());
        Assert.Equal("آیین‌نامهٔ وام ازدواج.txt", cite["title"].S());
        Assert.StartsWith("ماده ۵", cite["heading"].S());
        Assert.Contains("سیصد میلیون", cite["snippet"].S());
        Assert.DoesNotContain("[7]", final["answer"].S());
        Assert.Contains("[1]", final["answer"].S());

        // the prompt: rules, numbered sources as data, the question
        var request = app.Ai.Requests[before];
        Assert.Equal("system", request.Messages[0].Role);
        Assert.Contains("[n]", request.Messages[0].Content);
        var user = request.Messages[^1].Content;
        Assert.Contains("[1] «آیین‌نامهٔ وام ازدواج.txt»", user);
        Assert.Contains("<<<", user);
        Assert.EndsWith("پرسش: سقف تسهیلات ازدواج چقدر است؟", user);

        // stored with the retrieved passages; listed; feedback
        var convId = final["conversationId"].G();
        var messageId = final["messageId"].G();
        Assert.Contains((await reader.GetJson("/api/rag/conversations")).AsArray(), c => c!["id"].G() == convId);
        var conv = await reader.GetJson($"/api/rag/conversations/{convId}");
        var messages = conv["messages"]!.AsArray();
        Assert.Equal(["user", "assistant"], messages.Select(m => m!["role"].S()));
        Assert.Single(messages[1]!["citations"]!.AsArray());
        await reader.PostJson($"/api/rag/messages/{messageId}/feedback", new { value = -1, note = "قسط‌ها را دقیق‌تر بگو" });
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.Equal(-1, await c.ExecuteScalarAsync<int>("select feedback from docs.messages where id = @messageId", new { messageId }));
            var passages = await c.ExecuteScalarAsync<string>("select passages::text from docs.messages where id = @messageId", new { messageId });
            Assert.Contains("chunkId", passages);
            Assert.True(await c.ExecuteScalarAsync<bool>("select exists(select 1 from core.audit_log where action = 'documents.rag_asked' and object_id = @id)", new { id = convId.ToString() }));
        }
        var other = await app.Login("ask_admin");
        Assert.Equal(404, (int)(await other.PostAsJsonAsync($"/api/rag/messages/{messageId}/feedback", new { value = 1 })).StatusCode);

        // a follow-up keeps the conversation: history goes to the model
        var n = app.Ai.Requests.Count;
        Final(await Sse(reader, "/api/rag/ask", new { question = "و بازپرداخت آن؟", conversationId = convId }));
        var follow = app.Ai.Requests[n];
        Assert.Contains(follow.Messages, m => m.Role == "user" && m.Content == "سقف تسهیلات ازدواج چقدر است؟");
        Assert.Contains(follow.Messages, m => m.Role == "assistant");
        app.Ai.Responder = null;
    }

    [DbFact]
    public async Task NotFoundAndSearchModeDegradeWithoutTheModel()
    {
        var (admin, ws, lib, libSec) = await Setup("deg");
        await UploadId(admin, lib, "وام.txt", Loan);
        var (_, reader) = await Reader(admin, libSec, "deg_reader");
        await WaitJobs(app);

        var before = app.Ai.Requests.Count;
        var nf = Final(await Sse(reader, "/api/rag/ask", new { question = "قیمت بلیت هواپیمای کیش چند است؟", workspaceId = ws }));
        Assert.Equal("not_found", nf["mode"].S());
        Assert.Contains("پاسخ در اسناد پیدا نشد", nf["answer"].S());
        Assert.Empty(nf["citations"]!.AsArray());
        Assert.Equal(before, app.Ai.Requests.Count); // the model is not asked

        // the model answers «not found» by itself: no citations either
        app.Ai.Responder = _ => "پاسخ در اسناد پیدا نشد.";
        var said = Final(await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }));
        Assert.Equal("not_found", said["mode"].S());
        Assert.Empty(said["citations"]!.AsArray());
        app.Ai.Responder = null;

        // no AI at all: full-text search answers with the passages, still with citations
        app.Ai.Available = false;
        try
        {
            var events = await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws });
            var final = Final(events);
            Assert.Equal("search", final["mode"].S());
            Assert.Contains("سیصد میلیون", final["answer"].S());
            Assert.NotEmpty(final["citations"]!.AsArray());
            var search = await Search(reader, "سقف تسهیلات ازدواج");
            Assert.False(search["vector"]!.GetValue<bool>());
            Assert.True(search["found"]!.GetValue<bool>());
            var status = await reader.GetJson("/api/rag/status");
            Assert.False(status["chat"]!.GetValue<bool>());
        }
        finally { app.Ai.Available = true; }
    }

    [DbFact]
    public async Task AskThisDocumentAndTheLibraryAiSwitch()
    {
        var (admin, ws, lib, libSec) = await Setup("scope");
        var loan = await UploadId(admin, lib, "وام.txt", Loan);
        var loan2 = await UploadId(admin, lib, "وام-۲.txt", "ماده ۹- سقف تسهیلات قرض‌الحسنهٔ ازدواج کارکنان بانک پانصد میلیون ریال است.");
        var off = await Library(admin, ws, "scope-off", new { aiEnabled = false });
        var hidden = await UploadId(admin, off, "وام-قدیم.txt", "سقف تسهیلات قرض‌الحسنهٔ ازدواج در سال گذشته صد میلیون ریال بود.");
        var (_, reader) = await Reader(admin, libSec, "scope_reader");
        var offSec = (await admin.GetJson($"/api/libraries/{off}"))["securableId"].G();
        await Grant(admin, offSec, await UserIdOf("scope_reader"), Read);
        await WaitJobs(app);
        app.Ai.Responder = req => "پاسخ از منبع [1] و [2] و [3].";

        var only = Final(await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", documentId = loan2 }));
        Assert.All(only["sources"]!.AsArray(), s => Assert.Equal(loan2, s!["documentId"].G()));
        Assert.All(only["citations"]!.AsArray(), s => Assert.Equal(loan2, s!["documentId"].G()));

        var all = Final(await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }));
        var sources = all["sources"]!.AsArray().Select(s => s!["documentId"].G()).ToList();
        Assert.Contains(loan, sources);
        Assert.Contains(loan2, sources);
        Assert.DoesNotContain(hidden, sources); // library with AI switched off
        // ... while ordinary search still finds it
        Assert.Contains(hidden, DocumentIds(await Search(reader, "سقف تسهیلات ازدواج")));
        Assert.Equal(400, (int)(await reader.PostAsJsonAsync("/api/rag/ask", new { question = "سقف؟", documentId = hidden })).StatusCode);

        var convs = (await reader.GetJson($"/api/rag/conversations?documentId={loan2}")).AsArray();
        Assert.Single(convs);
        app.Ai.Responder = null;
    }

    /// <summary>
    /// The documents whose passages the model was given for an answer show it in their activity (who asked, which
    /// version), once per person and ten minutes; passages shown as search results without a model are no AI use.
    /// </summary>
    [DbFact]
    public async Task TheDocumentsAnAnswerWasWrittenFromShowItInTheirActivity()
    {
        var (admin, ws, lib, libSec) = await Setup("used");
        var loan = await UploadId(admin, lib, "وام.txt", Loan);
        var (readerId, reader) = await Reader(admin, libSec, "used_reader");
        await WaitJobs(app);
        app.Ai.Responder = req => req.JsonSchema is not null ? "{}" : "سقف تسهیلات ازدواج سیصد میلیون ریال است [1].";
        try
        {
            Assert.Equal("ai", Final(await Sse(reader, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }))["mode"].S());
            Final(await Sse(reader, "/api/rag/ask", new { question = "بازپرداخت تسهیلات ازدواج چند قسط است؟", documentId = loan }));
        }
        finally { app.Ai.Responder = null; }
        app.Ai.Available = false;
        try { Assert.Equal("search", Final(await Sse(admin, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }))["mode"].S()); }
        finally { app.Ai.Available = true; }
        // the model that went away did not read them either
        app.Ai.Responder = _ => throw new AiUnavailableException("سرویس مدل پاسخ نداد؛ کمی بعد دوباره تلاش کنید.");
        try { Assert.Equal("search", Final(await Sse(admin, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }))["mode"].S()); }
        finally { app.Ai.Responder = null; }

        var used = (await admin.GetJson($"/api/documents/{loan}/activity"))["items"]!.AsArray().Where(i => i!["action"].S() == "documents.ai_used").ToList();
        var row = Assert.Single(used)!;
        Assert.Equal(readerId, row["actorId"].G());
        Assert.Equal((await admin.GetJson($"/api/documents/{loan}"))["versionLabel"].S(), row["version"].S());

        // one that read them and wrote nothing did: the person sees the passages, and the documents who had them read
        app.Ai.Responder = _ => throw new AiUnavailableException("مدل پاسخی ننوشت.") { Reached = true };
        try
        {
            var shown = Final(await Sse(admin, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws }));
            Assert.Equal("search", shown["mode"].S());
            Assert.Contains("سیصد میلیون", shown["answer"].S());
        }
        finally { app.Ai.Responder = null; }
        Assert.Equal(2, (await admin.GetJson($"/api/documents/{loan}/activity"))["items"]!.AsArray().Count(i => i!["action"].S() == "documents.ai_used"));
    }

    private async Task<Guid> UserIdOf(string username)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<Guid>("select id from iam.users where username = @username", new { username });
    }

    [DbFact]
    public async Task NeverCitesWhatThePersonCannotRead()
    {
        var (admin, ws, lib, libSec) = await Setup("leak");
        var (outsiderId, outsider) = await Reader(admin, libSec, "leak_outsider");
        await UploadId(admin, lib, "عمومی.txt", "اطلاعیهٔ عمومی دربارهٔ ساعت کاری شعب در ایام نوروز.");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "هیئت‌مدیره" }))["id"].G();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        await BreakInheritance(admin, folderSec);
        var secret = await UploadId(admin, lib, "صورتجلسه.txt", "صورتجلسهٔ محرمانه: ادغام بانک با مؤسسهٔ اعتباری نور در اسفند تصویب شد.", folder);
        await WaitJobs(app);

        var before = app.Ai.Requests.Count;
        app.Ai.Responder = req => "طبق منبع [1] ادغام تصویب شد.";
        var events = await Sse(outsider, "/api/rag/ask", new { question = "ادغام بانک با مؤسسه اعتباری نور چه شد؟", workspaceId = ws });
        var final = Final(events);
        Assert.Equal("not_found", final["mode"].S());
        Assert.DoesNotContain(final["sources"]!.AsArray(), s => s!["documentId"].G() == secret);
        Assert.All(app.Ai.Requests.Skip(before), r => Assert.DoesNotContain(r.Messages, m => m.Content.Contains("ادغام بانک")));
        Assert.DoesNotContain(secret, DocumentIds(await Search(outsider, "ادغام مؤسسه اعتباری نور")));

        // access granted: the answer cites it; access taken away again: the stored citation disappears
        await Grant(admin, folderSec, outsiderId, Read);
        var granted = Final(await Sse(outsider, "/api/rag/ask", new { question = "ادغام بانک با مؤسسه اعتباری نور چه شد؟", workspaceId = ws }));
        Assert.Equal("ai", granted["mode"].S());
        Assert.Equal(secret, granted["citations"]![0]!["documentId"].G());
        var assignment = (await admin.GetJson($"/api/securables/{folderSec}/permissions"))["assignments"]!.AsArray()
            .Single(a => a!["principal"]!["id"]?.GetValue<Guid>() == outsiderId)!["id"].G();
        (await admin.DeleteAsync($"/api/securables/{folderSec}/permissions/{assignment}")).EnsureSuccessStatusCode();
        var conv = await outsider.GetJson($"/api/rag/conversations/{granted["conversationId"].G()}");
        var assistant = conv["messages"]!.AsArray().Last(m => m!["role"].S() == "assistant")!;
        Assert.Empty(assistant["citations"]!.AsArray());
        Assert.Equal(1, assistant["hiddenCitations"]!.GetValue<int>());
        app.Ai.Responder = null;
    }

    [DbFact]
    public async Task ModelFailuresArriveAsErrorEvents()
    {
        var (admin, ws, lib, libSec) = await Setup("fail");
        await UploadId(admin, lib, "وام.txt", Loan);
        await WaitJobs(app);
        app.Ai.Responder = _ => throw new AiBusyException(30);
        try
        {
            var events = await Sse(admin, "/api/rag/ask", new { question = "سقف تسهیلات ازدواج چقدر است؟", workspaceId = ws });
            var error = events.Single(e => e["type"].S() == "error");
            Assert.Contains("صف هوش مصنوعی", error["title"].S());
            Assert.DoesNotContain(events, e => e["type"].S() == "final");
            await using var c = await app.Database.Db.OpenAsync();
            Assert.Equal("error", await c.ExecuteScalarAsync<string>("select mode from docs.messages where id = @id", new { id = error["messageId"].G() }));
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task ValidationAndOwnership()
    {
        var (admin, ws, lib, libSec) = await Setup("val");
        var (_, reader) = await Reader(admin, libSec, "val_reader");
        Assert.Equal(422, (int)(await reader.PostAsJsonAsync("/api/rag/ask", new { question = "  " })).StatusCode);
        Assert.Equal(404, (int)(await reader.PostAsJsonAsync("/api/rag/ask", new { question = "سلام", conversationId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(404, (int)(await reader.PostAsJsonAsync("/api/rag/ask", new { question = "سلام", documentId = Guid.NewGuid() })).StatusCode);
        var final = Final(await Sse(admin, "/api/rag/ask", new { question = "چیزی که هیچ سندی ندارد", workspaceId = ws }));
        var id = final["conversationId"].G();
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/rag/conversations/{id}")).StatusCode);
        await admin.PutJson($"/api/rag/conversations/{id}", new { title = "عنوان تازه" });
        Assert.Equal("عنوان تازه", (await admin.GetJson($"/api/rag/conversations/{id}"))["title"].S());
        (await admin.DeleteAsync($"/api/rag/conversations/{id}")).EnsureSuccessStatusCode();
        Assert.Equal(404, (int)(await admin.GetAsync($"/api/rag/conversations/{id}")).StatusCode);
    }
}
