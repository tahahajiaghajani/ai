using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Documents;

/// <summary>API helpers for the documents tests: workspaces, libraries, uploads, permissions, SSE and waiting for
/// the ingest queue.</summary>
public static class DocsApi
{
    public static async Task<Guid> Workspace(HttpClient admin, string key) =>
        (await admin.PostJson("/api/workspaces", new { key, name = "فضای " + key }))["id"]!.GetValue<Guid>();

    public static async Task<Guid> Library(HttpClient c, Guid workspaceId, string key, object? settings = null) =>
        (await c.PostJson("/api/libraries", new { workspaceId, key, name = "کتابخانهٔ " + key, settings }))["id"]!.GetValue<Guid>();

    public static async Task<HttpResponseMessage> UploadRaw(HttpClient c, Guid libraryId, string name, byte[] content, Guid? folderId = null, string query = "",
        Dictionary<string, string>? fields = null, string path = "upload")
    {
        using var form = new MultipartFormDataContent();
        foreach (var (k, v) in fields ?? []) form.Add(new StringContent(v), k);
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", name);
        var url = $"/api/documents/{path}?libraryId={libraryId}" + (folderId is { } f ? $"&folderId={f}" : "") + query;
        return await c.PostAsync(url, form);
    }

    /// <summary>Uploads one file; returns the result item ({name, outcome, documentId, version, status, error}).</summary>
    public static async Task<JsonNode> Upload(HttpClient c, Guid libraryId, string name, byte[] content, Guid? folderId = null, string query = "",
        Dictionary<string, string>? fields = null)
    {
        var r = await (await UploadRaw(c, libraryId, name, content, folderId, query, fields)).Json();
        return r.AsArray().Single()!;
    }

    public static async Task<Guid> UploadId(HttpClient c, Guid libraryId, string name, string text, Guid? folderId = null, string query = "")
    {
        var item = await Upload(c, libraryId, name, TestFiles.Utf8(text), folderId, query);
        Assert.True(item["documentId"] is not null, item.ToJsonString());
        return item["documentId"]!.GetValue<Guid>();
    }

    public static async Task<HttpResponseMessage> NewVersion(HttpClient c, Guid documentId, string name, byte[] content, string url = "versions", Dictionary<string, string>? fields = null)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (k, v) in fields ?? []) form.Add(new StringContent(v), k);
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(file, "file", name);
        return await c.PostAsync($"/api/documents/{documentId}/{url}", form);
    }

    /// <summary>Gives a person a permission level on a securable (breaking inheritance with a copy, as SharePoint does).</summary>
    public static async Task Grant(HttpClient admin, Guid securableId, Guid userId, Guid levelId, string effect = "allow", JsonNode? rowFilter = null) =>
        await admin.PostJson($"/api/securables/{securableId}/permissions",
            new { principalType = "user", principalId = userId, permissionLevelId = levelId, effect, rowFilter, breakInheritance = true });

    /// <summary>Unique permissions: inheritance broken without copying, so only later grants apply.</summary>
    public static async Task BreakInheritance(HttpClient admin, Guid securableId) =>
        await admin.PostJson($"/api/securables/{securableId}/inheritance", new { action = "break", copy = false });

    /// <summary>Waits until the ingest/AI jobs of the documents module are done (a failed one fails the test).</summary>
    public static async Task WaitJobs(TestApp app, int seconds = 90)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            await using var c = await app.Database.Db.OpenAsync();
            var failed = await c.QueryFirstOrDefaultAsync<string?>("""
                select kind || ': ' || coalesce(last_error, status) from core.jobs
                where kind like 'docs.%' and (status in ('failed','dead') or (status = 'queued' and attempts > 0 and last_error is not null))
                limit 1
                """);
            if (failed is not null) throw new InvalidOperationException("documents job failed: " + failed);
            var n = await c.ExecuteScalarAsync<long>("select count(*) from core.jobs where kind like 'docs.%' and status in ('queued','running') and priority >= 0");
            if (n == 0) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("documents jobs did not finish");
    }

    /// <summary>Server-sent events of a POST as JSON objects.</summary>
    public static async Task<List<JsonNode>> Sse(HttpClient c, string url, object body)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"{(int)res.StatusCode}: {text}");
        Assert.StartsWith("text/event-stream", res.Content.Headers.ContentType?.ToString());
        return text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Where(e => e.StartsWith("data:"))
            .Select(e => JsonNode.Parse(e[5..].Trim())!)
            .ToList();
    }

    public static JsonNode Final(List<JsonNode> events) => events.Single(e => e["type"]!.GetValue<string>() == "final");

    public static Guid G(this JsonNode? n) => n!.GetValue<Guid>();
    public static string S(this JsonNode? n) => n!.GetValue<string>();

    /// <summary>The current version of a document as its editors and approvers see it (what submit/approve/reject name).</summary>
    public static async Task<Guid> CurrentVersion(HttpClient c, Guid documentId) => (await c.GetJson($"/api/documents/{documentId}"))["currentVersionId"].G();

    public static async Task<JsonNode> Search(HttpClient c, string q, string extra = "") => await c.GetJson($"/api/rag/search?q={Uri.EscapeDataString(q)}{extra}");

    public static List<Guid> DocumentIds(JsonNode search) => search["results"]!.AsArray().Select(r => r!["documentId"].G()).Distinct().ToList();

    public static readonly Guid Read = BuiltinLevels.ReadLevel.Id;
    public static readonly Guid ViewOnly = BuiltinLevels.ViewOnly.Id;
    public static readonly Guid Contribute = BuiltinLevels.ContributeLevel.Id;
    public static readonly Guid Edit = BuiltinLevels.Edit.Id;
    public static readonly Guid Approve = BuiltinLevels.Approve.Id;
    public static readonly Guid Full = BuiltinLevels.FullControl.Id;

    public static JsonSerializerOptions Web { get; } = new(JsonSerializerDefaults.Web);
}
