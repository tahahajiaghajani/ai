using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>Helpers of the forms API tests.</summary>
public static class FormsKit
{
    public static async Task<Guid> Workspace(HttpClient admin, string key) =>
        Guid.Parse((await admin.PostJson("/api/workspaces", new { key, name = "فضای " + key }))["id"]!.GetValue<string>());

    /// <summary>Creates a form, saves the schema as draft and (by default) publishes it.</summary>
    public static async Task<Guid> Form(HttpClient admin, Guid workspaceId, string key, string schemaJson, bool publish = true, string kind = "list")
    {
        var id = Guid.Parse((await admin.PostJson("/api/forms", new { workspaceId, key, title = "فرم " + key, kind }))["id"]!.GetValue<string>());
        var detail = await admin.GetJson($"/api/forms/{id}");
        await admin.PutJson($"/api/forms/{id}", new { schema = JsonNode.Parse(schemaJson), rev = detail["draftRev"]!.GetValue<int>() });
        if (publish) await admin.PostJson($"/api/forms/{id}/publish", new { note = "نسخهٔ نخست" });
        return id;
    }

    public static async Task<Guid> SecurableOf(HttpClient c, Guid formId) =>
        Guid.Parse((await c.GetJson($"/api/forms/{formId}"))["form"]!["securableId"]!.GetValue<string>());

    public static async Task<JsonNode> Create(HttpClient c, Guid formId, object data, string? status = null) =>
        await c.PostJson($"/api/forms/{formId}/records", new { data, status });

    public static async Task<HttpResponseMessage> TryCreate(HttpClient c, Guid formId, object data) =>
        await c.PostAsJsonAsync($"/api/forms/{formId}/records", new { data });

    public static async Task<JsonNode> List(HttpClient c, Guid formId, object? query = null) =>
        await c.PostJson($"/api/forms/{formId}/records/query", query ?? new { });

    public static async Task<Guid> Upload(HttpClient c, string name, byte[] bytes, string contentType)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(file, "file", name);
        var r = await (await c.PostAsync("/api/files", content)).Json();
        return Guid.Parse(r[0]!["id"]!.GetValue<string>());
    }

    public static async Task Grant(HttpClient admin, Guid securableId, Guid userId, Guid levelId, string? rowFilter = null) =>
        await admin.PostJson($"/api/securables/{securableId}/permissions", new
        {
            principalType = "user",
            principalId = userId,
            permissionLevelId = levelId,
            rowFilter = rowFilter is null ? null : JsonNode.Parse(rowFilter),
        });

    public static async Task SetAttributes(TestApp app, Guid userId, string json)
    {
        await using var c = await app.Database.Db.OpenAsync();
        await c.ExecuteAsync("update iam.users set attributes = @a::jsonb where id = @userId", new { a = json, userId });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    public static async Task<int> Status(this Task<HttpResponseMessage> response) => (int)(await response).StatusCode;

    public static async Task<JsonNode> ErrorBody(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    /// <summary>Waits for queued jobs of a kind to finish (the worker runs inside TestApp).</summary>
    public static async Task WaitJobs(TestApp app, string kind, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTime.UtcNow < until)
        {
            await using var c = await app.Database.Db.OpenAsync();
            var pending = await c.ExecuteScalarAsync<long>("select count(*) from core.jobs where kind = @kind and status in ('queued','running')", new { kind });
            if (pending == 0) return;
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.System);
            await Task.Delay(200);
        }
        throw new TimeoutException($"jobs {kind} did not finish");
    }
}
