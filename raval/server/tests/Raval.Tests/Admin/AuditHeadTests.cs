using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The audit chain's head for auditors: a signed file to download and keep away from the server, and the page's check of
/// the database against such a file — both only for those who may read the audit log, both audited.
/// </summary>
public class AuditHeadTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task AuditorsKeepTheChainHeadAndCheckTheLogAgainstIt()
    {
        await app.User("ah_auditor", displayName: "ممیز زنجیره", levels: [BuiltinLevels.Auditor]);
        await app.User("ah_plain");
        var auditor = await app.Login("ah_auditor");
        var plain = await app.Login("ah_plain");
        for (var i = 0; i < 50 && !await app.Db.Scalar<bool>("select exists(select 1 from core.audit_anchors where kind = 'switch')"); i++)
            await Task.Delay(100); // the sealer starts the keyed chain at its first run
        await app.Get<AuditSealer>().SealOnce();

        var r = await auditor.GetAsync("/api/admin/audit/chain/head");
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("raval-audit-head-", (r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName ?? "").Trim('"'));
        var file = JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject();
        var head = ChainHead.Parse(file, out var error);
        Assert.True(head is not null, error);
        Assert.Equal(app.Get<AuditService>().Key!.Id, head.KeyId);
        Assert.Equal(head.Seq, (await app.Db.Scalar<long?>("select max(seq) from core.audit_log")) ?? 0);
        Assert.True(await app.Db.Scalar<bool>(
            "select exists(select 1 from core.audit_log where action = 'audit.head_exported' and actor_name = 'ممیز زنجیره' and details->>'trigger' = 'download')"));
        var history = await auditor.GetJson("/api/admin/audit/chain/history");
        Assert.True(history["keyed"]!.GetValue<bool>());
        Assert.NotNull(history["switch"]);
        Assert.Contains(history["heads"]!.AsArray(), h => h!["seq"]!.GetValue<long>() == head.Seq && h["createdByName"]?.GetValue<string>() == "ممیز زنجیره");

        // the file checks the database: it matches, a changed one is refused for its signature
        await app.Get<AuditSealer>().SealOnce();
        var check = await auditor.PostJson("/api/admin/audit/chain/head/verify", file);
        Assert.True(check["ok"]!.GetValue<bool>(), check.ToJsonString());
        Assert.True(check["headsChecked"]!.GetValue<int>() >= 1);
        Assert.Equal(head.Seq, check["head"]!["seq"]!.GetValue<long>());
        Assert.Equal("head", await app.Db.Scalar<string>("select trigger from core.audit_verifications order by id desc limit 1"));
        var changed = JsonNode.Parse(file.ToJsonString())!.AsObject();
        changed["hash"] = new string('0', 64);
        check = await auditor.PostJson("/api/admin/audit/chain/head/verify", changed);
        Assert.False(check["ok"]!.GetValue<bool>());
        Assert.Contains("امضای", check["message"]!.GetValue<string>());
        Assert.Equal(400, await auditor.Status(HttpMethod.Post, "/api/admin/audit/chain/head/verify", new { format = "something else" }));

        // only for those who may read the audit log
        Assert.Equal(403, await plain.Status(HttpMethod.Get, "/api/admin/audit/chain/head"));
        Assert.Equal(403, await plain.Status(HttpMethod.Post, "/api/admin/audit/chain/head/verify", file));
    }
}
