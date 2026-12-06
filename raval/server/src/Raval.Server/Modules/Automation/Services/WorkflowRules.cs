using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Automation.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// The actions after the transitions of a form's workflow, kept as rules of the form (<see cref="IWorkflowActions"/>): one
/// rule per transition that has actions — trigger «تغییر وضعیت» of the status field from the statuses the transition leaves
/// (for one from any status, those no other transition to the same status names) to the status it enters — written when the
/// form is published, in the publishing transaction, as the person who published it (the rule's author: it runs with
/// their rights, as every rule does, and stops when they lose design rights on the form). Each is validated as a rule that
/// person writes against the version being published. A transition taken writes one history row, so the outbox queues
/// its actions once (auto.runs is unique per rule, event and record). Rules of transitions that no longer have actions
/// are removed; the rules page shows these rules read-only (<see cref="RuleStore"/> refuses to change them).
/// </summary>
public sealed class WorkflowRules(Db db, AccessService access, Securables securables, AuditService audit, RuleValidator validator) : IWorkflowActions
{
    private sealed record Wanted(WorkflowTransition Transition, RuleInput Input);

    private sealed class Existing
    {
        public Guid Id { get; set; }
        public string WorkflowTransition { get; set; } = "";
        public Guid SecurableId { get; set; }
        public string Name { get; set; } = "";
        public bool Enabled { get; set; }
        public JsonObject Trigger { get; set; } = [];
        public JsonArray Actions { get; set; } = [];
        public Guid OwnerId { get; set; }
        public string? Description { get; set; }
    }

    public static string RuleName(WorkflowTransition t) => $"گردش کار: {t.Label}";

    private static List<Wanted> Rules(Guid formId, ParsedSchema parsed)
    {
        if (parsed.Workflow is not { } wf) return [];
        var list = new List<Wanted>();
        foreach (var t in wf.Transitions)
        {
            if (t.Actions.Count == 0) continue;
            var sources = wf.Sources(t);
            if (sources.Count == 0) continue; // a transition from any status that others replace everywhere is never taken
            var actions = (JsonArray)t.Actions.DeepClone();
            // stable ids: the same actions published again are the same rule
            for (var i = 0; i < actions.Count; i++)
                if (actions[i] is JsonObject a && string.IsNullOrEmpty(Js.Str(a, "id"))) a["id"] = $"wf{i + 1}";
            list.Add(new Wanted(t, new RuleInput(null, formId, RuleName(t),
                $"اقدام‌های پس از گذار «{t.Label}» در گردش کار فرم؛ در طراح فرم تغییر می‌کند.", true,
                new JsonObject
                {
                    ["type"] = TriggerTypes.Status,
                    ["field"] = wf.Field,
                    ["from"] = new JsonArray(sources.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                    ["to"] = new JsonArray(JsonValue.Create(t.To)),
                },
                null, null, actions, "owner", null, null)));
        }
        return list;
    }

    public async Task<IDictionary<string, string[]>> Check(UserContext publisher, Guid formId, JsonObject schema, CancellationToken ct)
    {
        var parsed = ParsedSchema.Parse((JsonObject)schema.DeepClone());
        var errors = new List<string>();
        foreach (var w in Rules(formId, parsed))
        {
            var (_, e) = await validator.Validate(publisher, w.Input, null, ct, parsed);
            foreach (var (_, messages) in e) errors.AddRange(messages.Select(m => $"اقدام‌های پس از گذار «{w.Transition.Label}»: {m}"));
        }
        return errors.Count == 0 ? new Dictionary<string, string[]>() : new Dictionary<string, string[]> { ["workflow"] = [.. errors.Distinct()] };
    }

    public async Task Sync(NpgsqlTransaction tx, UserContext publisher, Guid formId, JsonObject schema, CancellationToken ct)
    {
        var c = tx.Connection!;
        var parsed = ParsedSchema.Parse((JsonObject)schema.DeepClone());
        var existing = (await c.QueryAsync<Existing>(tx.Cmd("""
            select id, workflow_transition, securable_id, name, enabled, trigger, actions, owner_id, description from auto.rules
            where form_id = @formId and workflow_transition is not null and deleted_at is null for update
            """, new { formId }, ct))).ToDictionary(r => r.WorkflowTransition, StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var created = false;
        foreach (var w in Rules(formId, parsed))
        {
            var (v, errors) = await validator.Validate(publisher, w.Input, null, ct, parsed);
            if (v is null)
                throw ApiException.Validation(new Dictionary<string, string[]>
                {
                    ["workflow"] = [.. errors.SelectMany(x => x.Value).Select(m => $"اقدام‌های پس از گذار «{w.Transition.Label}»: {m}").Distinct()],
                }, "طرح فرم خطا دارد و منتشر نمی‌شود.");
            kept.Add(w.Transition.Id);
            var summary = new
            {
                name = v.Name, form = formId, workflowTransition = w.Transition.Id, trigger = v.TriggerType,
                actions = v.Actions.OfType<JsonObject>().Select(a => Js.Str(a, "type")).ToArray(),
                webhooks = v.Actions.OfType<JsonObject>().Where(a => Js.Str(a, "type") == ActionTypes.Webhook).Select(a => Js.Str(a, "url")).ToArray(),
            };
            if (existing.TryGetValue(w.Transition.Id, out var row))
            {
                if (row.Enabled && row.Name == v.Name && row.OwnerId == publisher.Id && row.Description == v.Description
                    && JsonNode.DeepEquals(row.Trigger, v.Trigger) && JsonNode.DeepEquals(row.Actions, v.Actions)) continue;
                var version = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                    update auto.rules set name = @name, description = @desc,
                      enabled_at = case when enabled then enabled_at else now() end, enabled = true,
                      trigger_type = @type, trigger = @trigger, condition = null, condition_text = null, actions = @actions,
                      run_as = 'owner', owner_id = @owner, rate_limit = @rate, next_run_at = null, last_error = null, last_error_at = null,
                      version = version + 1, updated_by = @owner, updated_at = now()
                    where id = @id
                    returning version
                    """, new
                {
                    id = row.Id, name = v.Name, desc = v.Description, type = v.TriggerType, trigger = new Jsonb(v.Trigger), actions = new Jsonb(v.Actions),
                    owner = publisher.Id, rate = v.RateLimit,
                }, ct));
                if (row.Name != v.Name) await securables.Rename(tx, row.SecurableId, v.Name, ct);
                await audit.Write(publisher, "automation.rule_updated", RuleStore.SecurableType, row.Id.ToString(),
                    new { rule = summary, previousAuthor = row.OwnerId == publisher.Id ? (Guid?)null : row.OwnerId, version }, v.WorkspaceId, tx, ct);
            }
            else
            {
                var id = Guid.CreateVersion7();
                var sid = await securables.Create(tx, RuleStore.SecurableType, v.ParentSecurableId, v.Name, publisher.Id, v.WorkspaceId, ct: ct);
                await c.ExecuteAsync(tx.Cmd("""
                    insert into auto.rules (id, workspace_id, form_id, securable_id, name, description, enabled, enabled_at, trigger_type, trigger, condition,
                      condition_text, actions, run_as, owner_id, rate_limit, next_run_at, created_by, updated_by, workflow_transition)
                    values (@id, @ws, @form, @sid, @name, @desc, true, now(), @type, @trigger, null, null, @actions, 'owner', @owner, @rate, null, @owner, @owner,
                      @transition)
                    """, new
                {
                    id, ws = v.WorkspaceId, form = formId, sid, name = v.Name, desc = v.Description, type = v.TriggerType, trigger = new Jsonb(v.Trigger),
                    actions = new Jsonb(v.Actions), owner = publisher.Id, rate = v.RateLimit, transition = w.Transition.Id,
                }, ct));
                await audit.Write(publisher, "automation.rule_created", RuleStore.SecurableType, id.ToString(), summary, v.WorkspaceId, tx, ct);
                created = true;
            }
        }
        foreach (var (transition, row) in existing.Where(x => !kept.Contains(x.Key)))
        {
            await c.ExecuteAsync(tx.Cmd("update auto.rules set deleted_at = now(), enabled = false, updated_by = @by, updated_at = now() where id = @id",
                new { id = row.Id, by = publisher.Id }, ct));
            var workspaceId = await c.ExecuteScalarAsync<Guid>(tx.Cmd("select workspace_id from auto.rules where id = @id", new { id = row.Id }, ct));
            await audit.Write(publisher, "automation.rule_deleted", RuleStore.SecurableType, row.Id.ToString(),
                new { name = row.Name, form = formId, workflowTransition = transition }, workspaceId, tx, ct);
        }
        if (created) db.AfterCommit(access.InvalidateSecurables);
    }
}
