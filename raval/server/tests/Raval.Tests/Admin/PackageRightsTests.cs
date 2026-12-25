using System.Net.Http.Headers;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Who may take the whole server away in one file or put one in its place (docs/spec/DEMO.md §2.2, §2.3): a system
/// administrator who manages the backups, in a session of their own. One who manages backups without being a system
/// administrator, an administrator of another area, and any API token — /api/admin/backups stays in the admin scope on
/// purpose, and the endpoints themselves refuse tokens (<c>session_required</c>) — are refused.
/// </summary>
public class PackageRightsTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static async Task<(int Status, string Code)> Upload(HttpClient c)
    {
        using var content = new ByteArrayContent("PK not really"u8.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var r = await c.PostAsync("/api/admin/backups/import?fileName=x.ravbak", content);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, text.Length > 0 && text.TrimStart().StartsWith('{') ? System.Text.Json.Nodes.JsonNode.Parse(text).Str("code") : "");
    }

    [DbFact]
    public async Task Only_a_system_administrator_who_manages_backups_in_a_session_of_their_own_exports_or_restores()
    {
        await app.User("pr_operator", levels: BuiltinLevels.Operator); // manages backups, not a system administrator
        await app.User("pr_security", levels: BuiltinLevels.SecurityAdmin); // an administrator without the backups
        await app.User("pr_admin", admin: true);
        // an export as the job writes it: its name in the backups folder, of the size its row records
        var export = Guid.NewGuid();
        var fileName = ExportService.FileName(DateTime.UtcNow);
        Directory.CreateDirectory(app.Options.BackupsDir);
        var file = Path.Combine(app.Options.BackupsDir, fileName);
        File.WriteAllText(file, "package");
        await app.Db.Exec("""
            insert into core.backups (id, kind, status, file_name, directory, size_bytes, finished_at) values (@export, 'export', 'ok', @fileName, @dir, @size, now())
            """, new { export, fileName, dir = app.Options.BackupsDir, size = new FileInfo(file).Length });

        foreach (var name in new[] { "pr_operator", "pr_security" })
        {
            var c = await app.Login(name);
            Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/admin/backups/export"));
            Assert.Equal(403, (await Upload(c)).Status);
            Assert.Equal(403, await c.Status(HttpMethod.Get, $"/api/admin/backups/{export}/download"));
            Assert.Equal(403, await c.Status(HttpMethod.Post, $"/api/admin/backups/import/{Guid.NewGuid()}/restore", new { confirm = "بازگردانی", password = "x" }));
            Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/admin/backups/import/demo"));
        }
        // «شروع سریع»: no card for one who manages backups without being a system administrator, a refusal for the rest
        Assert.False((await (await app.Login("pr_operator")).GetJson("/api/admin/backups/quick-start"))["show"]!.GetValue<bool>());
        Assert.Equal(403, await (await app.Login("pr_security")).Status(HttpMethod.Get, "/api/admin/backups/quick-start"));
        Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from core.jobs where kind = 'admin.export'"));
        // the operator still sees the outcome of the last restore on the backups tab
        Assert.Equal(200, await (await app.Login("pr_operator")).Status(HttpMethod.Get, "/api/admin/backups/restore/last"));

        // a system administrator's API token never does it, whatever its scopes
        var tokenAdmin = await app.User("pr_token_admin", admin: true);
        var token = "rv_" + Tokens.New();
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update iam.users set is_service = true where id = @tokenAdmin", new { tokenAdmin });
            await c.ExecuteAsync("""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at)
                values (gen_random_uuid(), @tokenAdmin, 'integration', @hash, '{admin}', now() + interval '30 days')
                """, new { tokenAdmin, hash = Tokens.Sha256(token) });
        }
        var api = app.TokenClient(token);
        Assert.Equal(200, await api.Status(HttpMethod.Get, "/api/admin/backups")); // the scope reaches the prefix
        foreach (var (method, url) in new[]
                 {
                     (HttpMethod.Post, "/api/admin/backups/export"),
                     (HttpMethod.Get, $"/api/admin/backups/{export}/download"),
                     (HttpMethod.Post, $"/api/admin/backups/import/{Guid.NewGuid()}/restore"),
                     (HttpMethod.Post, "/api/admin/backups/import/demo"),
                 })
        {
            var (status, body) = await api.Send(method, url, method == HttpMethod.Post ? new { confirm = "بازگردانی", password = PackageServer.Password } : null);
            Assert.Equal((403, "session_required"), (status, body.Str("code")));
        }
        Assert.Equal((403, "session_required"), await Upload(api));
        Assert.False((await api.GetJson("/api/admin/backups/quick-start"))["show"]!.GetValue<bool>());
        Assert.True(ApiScopes.Allows(["admin"], "POST", "/api/admin/backups/import"));
        Assert.False(ApiScopes.Allows(["identity"], "POST", "/api/admin/backups/import"));
        Assert.False(ApiScopes.Allows(["read", "admin"], "POST", "/api/admin/backups/export"));

        // the system administrator in a session: the home page offers «شروع سریع» on a system with nothing of its own
        var admin = await app.Login("pr_admin");
        var quick = await admin.GetJson("/api/admin/backups/quick-start");
        Assert.True(quick["show"]!.GetValue<bool>());
        Assert.Null(quick["demo"]);
        Assert.Equal(404, await admin.Status(HttpMethod.Post, "/api/admin/backups/import/demo"));
        Assert.Equal(404, await admin.Status(HttpMethod.Get, $"/api/admin/backups/{Guid.NewGuid()}/download"));
        var (s1, b1) = await admin.Send(HttpMethod.Post, $"/api/admin/backups/import/{Guid.NewGuid()}/restore", new { confirm = "بازگردانی", password = "x" });
        Assert.Equal(404, s1);
        Assert.Matches("[\u0600-\u06FF]", b1.Str("title"));
        using (var r = await admin.GetAsync($"/api/admin/backups/{export}/download"))
            Assert.Equal("package", await r.Content.ReadAsStringAsync());
    }
}
