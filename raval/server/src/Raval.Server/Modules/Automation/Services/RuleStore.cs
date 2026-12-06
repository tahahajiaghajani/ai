using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Automation.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// Rules: create, change, switch on/off, delete. A rule is a securable under its form (or its workspace) and inherits
/// that ACL: managing it needs ManageLists there, reading its run log ViewItems. The person who saves a rule becomes
/// its author — the identity it runs as — so nobody can make a rule act with someone else's rights. Every change is
/// audited; webhook secrets are encrypted and never leave the server.
/// </summary>
public sealed class RuleStore(Db db, AccessService access, Securables securables, AuditService audit, RuleValidator validator)
{
    public const string SecurableType = "automation_rule";

    public async Task<RuleRow?> Get(Guid id, CancellationToken ct) =>
        await db.One<RuleRow>($"select {RuleRow.Columns} from auto.rules r where r.id = @id and r.deleted_at is null", new { id }, ct);

    /// <summary>The rule if the person may see it (404 otherwise) and holds <paramref name="need"/> (403 otherwise).</summary>
    public async Task<(RuleRow Rule, Perm Perms)> Visible(UserContext who, Guid id, Perm need, CancellationToken ct)
    {
        who.Require();
        var rule = await Get(id, ct) ?? throw ApiException.NotFound("قاعده پیدا نشد.");
        var perms = await access.Effective(who, rule.SecurableId, ct);
        if (!perms.Has(Perm.ViewItems) && !perms.Has(Perm.ManageLists)) throw ApiException.NotFound("قاعده پیدا نشد.");
        if (!perms.Has(need)) throw ApiException.Forbidden(need == Perm.ManageLists ? "برای تغییر این قاعده دسترسی طراحی لازم است." : "دسترسی لازم برای این کار را ندارید.");
        return (rule, perms);
    }

    /// <summary>A rule a form's workflow keeps changes only by publishing the form (<see cref="WorkflowRules"/>).</summary>
    private static void RefuseWorkflowRule(RuleRow rule)
    {
        if (rule.WorkflowTransition is not null)
            throw ApiException.BadRequest("این قاعده را گردش کار فرم ساخته است؛ اقدام‌های پس از گذار را در طراح فرم (گردش کار) تغییر دهید و فرم را منتشر کنید.");
    }

    private static DateTime? NextRun(ValidatedRule v) =>
        v.TriggerType == TriggerTypes.Schedule && TriggerDef.Parse(v.Trigger).Schedule is { } s ? ScheduleCalc.Next(s, DateTime.UtcNow) : null;

    private static object Summary(ValidatedRule v) => new
    {
        name = v.Name,
        form = v.FormId,
        trigger = v.TriggerType,
        runAs = v.RunAs,
        enabled = v.Enabled,
        actions = v.Actions.OfType<JsonObject>().Select(a => Js.Str(a, "type")).ToArray(),
        webhooks = v.Actions.OfType<JsonObject>().Where(a => Js.Str(a, "type") == ActionTypes.Webhook).Select(a => Js.Str(a, "url")).ToArray(),
    };

    public async Task<Guid> Create(UserContext who, RuleInput input, CancellationToken ct)
    {
        var (v, errors) = await validator.Validate(who, input, null, ct);
        if (v is null) throw ApiException.Validation(errors, "قاعده کامل یا درست نیست.");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, v.WorkspaceId, ct);
            var sid = await securables.Create(tx, SecurableType, v.ParentSecurableId, v.Name, who.Id, v.WorkspaceId, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into auto.rules (id, workspace_id, form_id, securable_id, name, description, enabled, enabled_at, trigger_type, trigger, condition,
                  condition_text, actions, run_as, owner_id, rate_limit, next_run_at, created_by, updated_by)
                values (@id, @ws, @form, @sid, @name, @desc, @enabled, now(), @type, @trigger, @condition, @text, @actions, @runAs, @owner, @rate, @next, @owner, @owner)
                """, new
            {
                id, ws = v.WorkspaceId, form = v.FormId, sid, name = v.Name, desc = v.Description, enabled = v.Enabled, type = v.TriggerType,
                trigger = new Jsonb(v.Trigger), condition = new Jsonb(v.Condition), text = v.ConditionText, actions = new Jsonb(v.Actions),
                runAs = v.RunAs, owner = who.Id, rate = v.RateLimit, next = NextRun(v),
            }, ct));
            await audit.Write(who, "automation.rule_created", SecurableType, id.ToString(), Summary(v), v.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task<int> Update(UserContext who, Guid id, RuleInput input, CancellationToken ct)
    {
        var (rule, _) = await Visible(who, id, Perm.ManageLists, ct);
        RefuseWorkflowRule(rule);
        var (v, errors) = await validator.Validate(who, input, rule, ct);
        if (v is null) throw ApiException.Validation(errors, "قاعده کامل یا درست نیست.");
        var version = 0;
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, rule.WorkspaceId, ct);
            var current = await c.ExecuteScalarAsync<int?>(tx.Cmd("select version from auto.rules where id = @id and deleted_at is null for update", new { id }, ct))
                ?? throw ApiException.NotFound("قاعده پیدا نشد.");
            if (input.Version is { } expected && expected != current)
                throw new ApiException(409, "version_conflict", "این قاعده را شخص دیگری در این فاصله تغییر داده است؛ صفحه را دوباره بارگذاری کنید.") { Extra = new { version = current } };
            version = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                update auto.rules set name = @name, description = @desc,
                  enabled_at = case when @enabled and not enabled then now() else enabled_at end, enabled = @enabled,
                  trigger_type = @type, trigger = @trigger, condition = @condition, condition_text = @text, actions = @actions,
                  run_as = @runAs, owner_id = @owner, rate_limit = @rate, next_run_at = @next, last_error = null, last_error_at = null,
                  version = version + 1, updated_by = @owner, updated_at = now()
                where id = @id
                returning version
                """, new
            {
                id, name = v.Name, desc = v.Description, enabled = v.Enabled, type = v.TriggerType, trigger = new Jsonb(v.Trigger),
                condition = new Jsonb(v.Condition), text = v.ConditionText, actions = new Jsonb(v.Actions), runAs = v.RunAs, owner = who.Id,
                rate = v.RateLimit, next = NextRun(v),
            }, ct));
            if (v.Name != rule.Name) await securables.Rename(tx, rule.SecurableId, v.Name, ct);
            await audit.Write(who, "automation.rule_updated", SecurableType, id.ToString(),
                new { rule = Summary(v), previousAuthor = rule.OwnerId == who.Id ? (Guid?)null : rule.OwnerId, version }, rule.WorkspaceId, tx, ct);
        }, ct);
        return version;
    }

    public async Task SetEnabled(UserContext who, Guid id, bool enabled, CancellationToken ct)
    {
        var (rule, _) = await Visible(who, id, Perm.ManageLists, ct);
        RefuseWorkflowRule(rule);
        if (rule.Enabled == enabled) return;
        var next = enabled && rule.Def.Schedule is { } s ? ScheduleCalc.Next(s, DateTime.UtcNow) : rule.NextRunAt;
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, rule.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update auto.rules set enabled = @enabled, enabled_at = case when @enabled then now() else enabled_at end, next_run_at = @next,
                  version = version + 1, updated_by = @by, updated_at = now()
                where id = @id
                """, new { id, enabled, next, by = who.Id }, ct));
            await audit.Write(who, enabled ? "automation.rule_enabled" : "automation.rule_disabled", SecurableType, id.ToString(), new { name = rule.Name }, rule.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var (rule, _) = await Visible(who, id, Perm.ManageLists, ct);
        RefuseWorkflowRule(rule);
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, rule.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("update auto.rules set deleted_at = now(), enabled = false, updated_by = @by, updated_at = now() where id = @id", new { id, by = who.Id }, ct));
            await audit.Write(who, "automation.rule_deleted", SecurableType, id.ToString(), new { name = rule.Name, form = rule.FormId }, rule.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>Actions as the browser sees them: header secrets replaced by the mask.</summary>
    public static JsonArray ClientActions(JsonArray actions)
    {
        var copy = (JsonArray)actions.DeepClone();
        foreach (var a in copy.OfType<JsonObject>())
            if (a["secretHeader"] is JsonObject sh && !string.IsNullOrEmpty(Js.Str(sh, "value"))) sh["value"] = WebhookSender.Mask;
        return copy;
    }

    public static JsonObject Json(RuleRow r, Perm perms, string? formTitle, string? ownerName) => new()
    {
        ["id"] = r.Id,
        ["workspaceId"] = r.WorkspaceId,
        ["formId"] = r.FormId,
        ["formTitle"] = formTitle,
        ["securableId"] = r.SecurableId,
        ["name"] = r.Name,
        ["description"] = r.Description,
        ["enabled"] = r.Enabled,
        ["trigger"] = r.Trigger.DeepClone(),
        ["condition"] = r.Condition?.DeepClone(),
        ["conditionText"] = r.ConditionText,
        ["actions"] = ClientActions(r.Actions),
        ["runAs"] = r.RunAs,
        ["ownerId"] = r.OwnerId,
        ["ownerName"] = ownerName,
        ["rateLimit"] = r.RateLimit,
        ["nextRunAt"] = r.NextRunAt,
        ["lastError"] = r.LastError,
        ["lastErrorAt"] = r.LastErrorAt,
        ["version"] = r.Version,
        // kept by the form's workflow: changed only from the form designer
        ["workflowTransition"] = r.WorkflowTransition,
        ["createdAt"] = r.CreatedAt,
        ["updatedAt"] = r.UpdatedAt,
        ["permissions"] = new JsonObject { ["manage"] = perms.Has(Perm.ManageLists), ["viewRuns"] = perms.Has(Perm.ViewItems) },
    };
}
