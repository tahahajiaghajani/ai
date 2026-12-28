using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>
/// A library's metadata columns end to end: required columns hold whenever readers could see a version (an upload
/// published at once, a new major version, a submit, an approval) — only a draft never published may lack them; column
/// defaults fill new documents; a bulk edit changes every document the person may edit and reports each one it does not.
/// </summary>
public class ColumnRulesTests(TestApp app) : IClassFixture<TestApp>
{
    private static object Number(bool required = true) => new { key = "number", label = "شمارهٔ نامه", type = "text", required };

    private async Task<(HttpClient Admin, Guid Ws)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        return (admin, await Workspace(admin, key));
    }

    private static Dictionary<string, string> Meta(string json) => new() { ["metadata"] = json };

    private static async Task<JsonNode> Problem(HttpResponseMessage r, int status)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(status == (int)r.StatusCode, $"{(int)r.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    private async Task<long> Count(string sql, object args)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    [DbFact]
    public async Task APublishedUploadNeedsItsRequiredColumns()
    {
        var (admin, ws) = await Setup("req1");
        var lib = await Library(admin, ws, "letters", new { versioning = "major", columns = new[] { Number() } });

        var refused = await Upload(admin, lib, "نامه.txt", TestFiles.Utf8("متن نامهٔ اول"));
        Assert.Equal("error", refused["outcome"].S());
        Assert.Contains("«شمارهٔ نامه» لازم است.", refused["error"].S());
        Assert.Equal(0, await Count("select count(*) from docs.documents where library_id = @lib", new { lib }));

        var created = await Upload(admin, lib, "نامه.txt", TestFiles.Utf8("متن نامهٔ اول"), fields: Meta("""{"number":"۱۲۳/الف"}"""));
        Assert.Equal("published", created["status"].S());
        var id = created["documentId"].G();

        // what readers see keeps them: the value is not emptied afterwards
        var p = await Problem(await admin.PutAsJsonAsync($"/api/documents/{id}", new { metadata = new { number = "" } }), 422);
        Assert.NotNull(p["errors"]!["number"]);
        Assert.Equal("۱۲۳/الف", (await admin.GetJson($"/api/documents/{id}"))["metadata"]!["number"].S());
    }

    [DbFact]
    public async Task ADraftMayLackThemUntilItIsPublished()
    {
        var (admin, ws) = await Setup("req2");
        var lib = await Library(admin, ws, "drafts", new
        {
            versioning = "major_minor",
            columns = new object[] { Number(), new { key = "year", label = "سال", type = "number" } },
        });

        // published at once: refused as in a library without drafts
        var direct = await Upload(admin, lib, "مستقیم.txt", TestFiles.Utf8("انتشار مستقیم"), query: "&publish=true");
        Assert.Equal("error", direct["outcome"].S());
        Assert.Contains("«شمارهٔ نامه» لازم است.", direct["error"].S());

        var draft = await Upload(admin, lib, "پیش‌نویس.txt", TestFiles.Utf8("متن پیش‌نویس"));
        Assert.Equal("draft", draft["status"].S());
        var id = draft["documentId"].G();
        // a draft nobody reads yet saves part of its metadata
        await admin.PutJson($"/api/documents/{id}", new { metadata = new { year = 1405 } });

        // neither a submit nor a new major version publishes it without the number
        var submit = await Problem(await admin.PostAsJsonAsync($"/api/documents/{id}/submit", new { versionId = await CurrentVersion(admin, id) }), 422);
        Assert.NotNull(submit["errors"]!["number"]);
        var major = await Problem(await NewVersion(admin, id, "پیش‌نویس.txt", TestFiles.Utf8("متن دوم"), fields: new() { ["major"] = "true" }), 422);
        Assert.NotNull(major["errors"]!["number"]);
        var minor = await (await NewVersion(admin, id, "پیش‌نویس.txt", TestFiles.Utf8("متن دوم"))).Json();
        Assert.Equal("draft", minor["status"].S());
        Assert.Equal("draft", (await admin.GetJson($"/api/documents/{id}"))["status"].S());

        await admin.PutJson($"/api/documents/{id}", new { metadata = new { number = "۷", year = 1405 } });
        await admin.PostJson($"/api/documents/{id}/submit", new { versionId = await CurrentVersion(admin, id) });
        Assert.Equal("published", (await admin.GetJson($"/api/documents/{id}"))["status"].S());
    }

    [DbFact]
    public async Task AColumnMadeRequiredLaterHoldsForApprovalsAndNewVersions()
    {
        var (admin, ws) = await Setup("req3");
        var approverId = await app.CreateUser("req3_approver");
        var approver = await app.Login("req3_approver");
        var lib = await Library(admin, ws, "approved", new { versioning = "major", contentApproval = true, columns = new[] { Number(required: false) } });
        await Grant(admin, (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G(), approverId, Approve);

        var pending = await Upload(admin, lib, "قرارداد.txt", TestFiles.Utf8("متن قرارداد"));
        Assert.Equal("pending_approval", pending["status"].S());
        var id = pending["documentId"].G();

        // the column becomes required while the document waits for its approver
        var settings = (await admin.GetJson($"/api/libraries/{lib}"))["settings"]!.AsObject();
        settings["columns"] = new JsonArray(JsonNode.Parse("""{"key":"number","label":"شمارهٔ نامه","type":"text","required":true}"""));
        await admin.PutJson($"/api/libraries/{lib}", new { settings });

        var approve = await Problem(await approver.PostAsJsonAsync($"/api/documents/{id}/approve", new { versionId = await CurrentVersion(approver, id) }), 422);
        Assert.NotNull(approve["errors"]!["number"]);
        Assert.Equal("pending_approval", (await admin.GetJson($"/api/documents/{id}"))["status"].S());
        // a new major version is not sent for approval without it either
        var replaced = await Upload(admin, lib, "قرارداد.txt", TestFiles.Utf8("متن دوم قرارداد"), query: "&replace=true");
        Assert.Equal("error", replaced["outcome"].S());
        Assert.Equal(1, await Count("select count(*) from docs.document_versions where document_id = @id", new { id }));

        await admin.PutJson($"/api/documents/{id}", new { metadata = new { number = "۵۵" } });
        await approver.PostJson($"/api/documents/{id}/approve", new { versionId = await CurrentVersion(approver, id) });
        Assert.Equal("published", (await admin.GetJson($"/api/documents/{id}"))["status"].S());
    }

    [DbFact]
    public async Task DefaultsFillNewDocuments()
    {
        var (admin, ws) = await Setup("req4");
        var kinds = new[] { new { value = "c", label = "بخشنامه" }, new { value = "d", label = "دستورالعمل" } };
        var bad = await admin.PostAsJsonAsync("/api/libraries", new
        {
            workspaceId = ws, key = "bad-default", name = "x",
            settings = new { columns = new object[] { new { key = "kind", label = "نوع", type = "select", options = kinds, @default = "zz" } } },
        });
        Assert.NotNull((await Problem(bad, 422))["errors"]!["columns[0].default"]);

        var lib = await Library(admin, ws, "defaults", new
        {
            columns = new object[]
            {
                new { key = "kind", label = "نوع", type = "select", required = true, options = kinds, @default = "c", help = "نوع سند را از فهرست انتخاب کنید." },
                new { key = "year", label = "سال", type = "number", @default = "۱۴۰۵" },
            },
        });
        var columns = (await admin.GetJson($"/api/libraries/{lib}"))["settings"]!["columns"]!;
        Assert.Equal(1405m, columns[1]!["default"]!.GetValue<decimal>());
        Assert.Equal("نوع سند را از فهرست انتخاب کنید.", columns[0]!["help"].S());

        // the required column is filled by its default, so the document is published
        var item = await Upload(admin, lib, "الف.txt", TestFiles.Utf8("سند اول"));
        Assert.Equal("published", item["status"].S());
        var m = (await admin.GetJson($"/api/documents/{item["documentId"].G()}"))["metadata"]!;
        Assert.Equal("c", m["kind"].S());
        Assert.Equal(1405m, m["year"]!.GetValue<decimal>());
        // a value given on upload wins over the default
        var other = await Upload(admin, lib, "ب.txt", TestFiles.Utf8("سند دوم"), fields: Meta("""{"kind":"d"}"""));
        Assert.Equal("d", (await admin.GetJson($"/api/documents/{other["documentId"].G()}"))["metadata"]!["kind"].S());
    }

    [DbFact]
    public async Task ABulkEditChangesWhatThePersonMayEditAndReportsTheRest()
    {
        var (admin, ws) = await Setup("req5");
        var editorId = await app.CreateUser("req5_editor");
        var editor = await app.Login("req5_editor");
        var lib = await Library(admin, ws, "bulk", new
        {
            columns = new object[] { Number(required: false), new { key = "year", label = "سال", type = "number", required = true } },
        });
        await Grant(admin, (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G(), editorId, Contribute);
        async Task<Guid> Folder(string name) => (await admin.PostJson($"/api/libraries/{lib}/folders", new { name }))["id"].G();
        async Task<Guid> FolderSecurable(Guid folder) => (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        var open = await Folder("باز");
        var readOnly = await Folder("فقط خواندنی");
        var hidden = await Folder("پنهان");
        var roSec = await FolderSecurable(readOnly);
        await BreakInheritance(admin, roSec);
        await Grant(admin, roSec, editorId, Read);
        await BreakInheritance(admin, await FolderSecurable(hidden));

        async Task<Guid> Doc(string name, Guid folder) =>
            (await Upload(admin, lib, name, TestFiles.Utf8("متن " + name), folder, fields: Meta("""{"year":1404}""")))["documentId"].G();
        var a = await Doc("الف.txt", open);
        var b = await Doc("ب.txt", readOnly);
        var c = await Doc("ج.txt", hidden);

        var results = (await (await editor.PatchAsJsonAsync("/api/documents/bulk", new
        {
            ids = new[] { a, b, c },
            metadata = new { number = "۹" },
            addTags = new[] { "مهم" },
        })).Json()).AsArray();
        JsonNode Result(Guid id) => results.Single(r => r!["id"].G() == id)!;
        Assert.True(Result(a)["ok"]!.GetValue<bool>());
        Assert.Equal(403, Result(b)["status"]!.GetValue<int>());
        Assert.Equal(404, Result(c)["status"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(Result(b)["error"].S()));

        // the edited document keeps the values it was not given; the others are unchanged
        var docA = await admin.GetJson($"/api/documents/{a}");
        Assert.Equal("۹", docA["metadata"]!["number"].S());
        Assert.Equal(1404m, docA["metadata"]!["year"]!.GetValue<decimal>());
        Assert.Contains("مهم", docA["tags"]!.AsArray().Select(t => t.S()));
        Assert.Null((await admin.GetJson($"/api/documents/{b}"))["metadata"]!["number"]);
        Assert.Null((await admin.GetJson($"/api/documents/{c}"))["metadata"]!["number"]);
        Assert.Equal(1, await Count("select count(*) from core.audit_log where action = 'documents.updated' and object_id = @a", new { a = a.ToString() }));

        // a required value of a published document is not cleared in bulk either; tags come off
        var cleared = (await (await editor.PatchAsJsonAsync("/api/documents/bulk", new { ids = new[] { a }, metadata = new { year = (int?)null }, removeTags = new[] { "مهم" } })).Json()).AsArray();
        Assert.Equal(422, cleared[0]!["status"]!.GetValue<int>());
        Assert.Contains("«سال» لازم است.", cleared[0]!["error"].S());
        var untagged = (await (await editor.PatchAsJsonAsync("/api/documents/bulk", new { ids = new[] { a }, removeTags = new[] { "مهم" } })).Json()).AsArray();
        Assert.True(untagged[0]!["ok"]!.GetValue<bool>());
        Assert.Empty((await admin.GetJson($"/api/documents/{a}"))["tags"]!.AsArray());

        // nothing to change, or too many documents at once, is refused as a whole
        Assert.Equal(400, (int)(await editor.PatchAsJsonAsync("/api/documents/bulk", new { ids = new[] { a } })).StatusCode);
        Assert.Equal(400, (int)(await editor.PatchAsJsonAsync("/api/documents/bulk", new { ids = Enumerable.Range(0, 501).Select(_ => Guid.NewGuid()), addTags = new[] { "x" } })).StatusCode);
    }
}
