using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Demo;

/// <summary>
/// What the PMO workspace (<see cref="DemoPmo"/>) needs beyond <see cref="DemoContext"/>: a custom permission level, and a
/// change to a list's record through the path of its single change (PATCH /api/forms/{id}/records/{rid}), which is how a
/// status of «پروژه‌ها» moves along its workflow.
/// </summary>
public static class DemoPmoHelpers
{
    /// <summary>
    /// The custom permission level <paramref name="code"/> on items (object scope; <paramref name="perms"/> beyond items are
    /// dropped), created as POST /api/permission-levels creates one — by the administrator, who holds manage_security,
    /// audited «permissions.level_created» — unless a level of that code exists already. No service makes levels (the
    /// endpoint writes them itself), so this is the demo's SQL for what has no service (docs/spec/DEMO.md §4.1).
    /// </summary>
    public static async Task<Guid> EnsurePermissionLevel(this DemoContext ctx, string code, string name, string description, Perm perms,
        CancellationToken ct = default)
    {
        var db = ctx.Service<Db>();
        if (await db.Scalar<Guid?>("select id from iam.permission_levels where code = @code", new { code }, ct) is { } existing) return existing;
        var levelPerms = perms & (Perm)Perms.ObjectMask;
        return await ctx.With(DemoSeeder.AdminUsername, async (sp, who) =>
        {
            await sp.GetRequiredService<AccessService>().DemandGlobal(who, Perm.ManageSecurity, ct);
            var audit = sp.GetRequiredService<AuditService>();
            var id = Uuid7.New();
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.permission_levels (id, code, name, description, permissions, scope, sort)
                    values (@id, @code, @name, @description, @p, 'object', 500)
                    """, new { id, code, name, description, p = (long)levelPerms }, ct));
                await audit.Write(who, "permissions.level_created", "permission_level", id.ToString(),
                    new { Code = code, Name = name, Scope = "object", permissions = Perms.Codes(levelPerms) }, tx: tx, ct: ct);
            }, ct);
            return id;
        });
    }

    /// <summary>
    /// Changes fields of a record as <paramref name="username"/>, as the record page and a board do (PATCH
    /// /api/forms/{id}/records/{rid} through <see cref="RecordPatch"/>: the person's permissions, the form's rules and its
    /// workflow apply — a status moves only along a transition the person may take). Returns the record's new version.
    /// </summary>
    /// <param name="expectedVersion">The version the change starts from (the last <see cref="RecordSaveResult.Version"/> or
    /// the previous call's result).</param>
    public static async Task<int> ChangeRecord(this DemoContext ctx, string username, string formKey, Guid recordId, int expectedVersion, JsonObject set,
        CancellationToken ct = default)
    {
        var saved = await ctx.With(username, async (sp, who) =>
        {
            var form = await sp.GetRequiredService<FormStore>().GetByKey(formKey, ct) ?? throw new InvalidOperationException($"demo: no form «{formKey}»");
            return await sp.GetRequiredService<RecordPatch>().Apply(who, form, recordId, new RecordPatchInput(set, expectedVersion), ct);
        });
        return saved["version"]?.GetValue<int>() ?? throw new InvalidOperationException($"demo: the change of a «{formKey}» record returned no version");
    }
}
