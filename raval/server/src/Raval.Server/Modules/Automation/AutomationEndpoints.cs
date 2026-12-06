using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;
using Raval.Modules.Automation.Services;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Automation;

public sealed record EnabledInput(bool Enabled);
public sealed record ValidateInput(RuleInput? Rule, Guid? RuleId);
public sealed record DryRunInput(RuleInput? Rule, Guid? RuleId, Guid RecordId);
public sealed record ManualRunInput(Guid RecordId);

/// <summary>/api/automation — rules, validation, dry runs, the manual button, the run log and the record page's runs.</summary>
public static class AutomationEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/automation", "automation");
        MapRules(g);
        MapRuns(g);
    }

    private static RuleInput Input(RuleRow r) => new(r.WorkspaceId, r.FormId, r.Name, r.Description, r.Enabled, r.Trigger, r.Condition, r.ConditionText,
        RuleStore.ClientActions(r.Actions), r.RunAs, r.RateLimit, r.Version);

    private static void MapRules(RouteGroupBuilder g)
    {
        // what the builder needs to know: allowed webhook hosts (rule managers only), limits, labels
        g.MapGet("/meta", async (Guid? workspaceId, Guid? formId, UserContext who, Db db, AccessService access, FormsBridge forms, WebhookSender webhooks,
            SettingsService settings, Identities identities, CancellationToken ct) =>
        {
            who.Require();
            var s = await settings.Get<AutomationSettings>(ct);
            // rules are managed with ManageLists on the workspace or on the rule's form; with no form chosen yet, on some
            // form of the workspace (a webhook such a person saves is checked against the same list)
            var manage = false;
            if (workspaceId is { } ws && await db.Scalar<Guid?>("select securable_id from core.workspaces where id = @ws", new { ws }, ct) is { } sid)
                manage = await access.Has(who, sid, Perm.ManageLists, ct);
            if (!manage && formId is { } fid && await forms.Form(fid, ct) is { } form && (workspaceId is null || form.WorkspaceId == workspaceId))
                manage = await access.Has(who, form.SecurableId, Perm.ManageLists, ct);
            if (!manage && formId is null && workspaceId is { } inWs && await access.AclIdsWith(who, Perm.ManageLists, ct) is { Count: > 0 } acls)
                manage = await db.Scalar<bool>("""
                    select exists (select 1 from forms.forms f join iam.securables s on s.id = f.securable_id
                                   where f.workspace_id = @inWs and f.deleted_at is null and s.acl_id = any(@acls))
                    """, new { inWs, acls = acls.ToArray() }, ct);
            return Results.Ok(new
            {
                enabled = s.Enabled,
                maxDepth = s.Depth,
                defaultRateLimit = s.DefaultRateLimit,
                allowedHosts = manage ? (await webhooks.AllowedHosts(ct)).ToArray() : Array.Empty<string>(),
                canRunAsSystem = await identities.SystemRefusal(who, ct) is null,
                triggers = TriggerTypes.Labels,
                actions = ActionTypes.Labels,
                placeholders = RuleContext.SystemPlaceholders,
                sources = RuleContext.SystemSources,
            });
        });

        g.MapGet("/rules", async (Guid? workspaceId, Guid? formId, UserContext who, Db db, AccessService access, RunLog runs, CancellationToken ct) =>
        {
            who.Require();
            if (workspaceId is null && formId is null) throw ApiException.BadRequest("فضای کاری یا فرم را مشخص کنید.");
            var rows = await db.Query<RuleRow>($"""
                select {RuleRow.Columns} from auto.rules r
                where r.deleted_at is null and (@workspaceId::uuid is null or r.workspace_id = @workspaceId) and (@formId::uuid is null or r.form_id = @formId)
                order by r.name
                """, new { workspaceId, formId }, ct);
            var visible = new List<(RuleRow Rule, Perm Perms)>();
            foreach (var r in rows)
            {
                var p = await access.Effective(who, r.SecurableId, ct);
                if (p.Has(Perm.ViewItems) || p.Has(Perm.ManageLists)) visible.Add((r, p));
            }
            var stats = await runs.Stats(who, visible.Where(v => v.Perms.Has(Perm.ViewItems)).Select(v => (v.Rule.Id, v.Rule.WorkspaceId, v.Rule.FormId)).ToList(), ct);
            var formIds = visible.Where(v => v.Rule.FormId is not null).Select(v => v.Rule.FormId!.Value).Distinct().ToArray();
            var titles = (await db.Query<(Guid Id, string Title)>("select id, title from forms.forms where id = any(@formIds)", new { formIds }, ct)).ToDictionary(x => x.Id, x => x.Title);
            var owners = visible.Select(v => v.Rule.OwnerId).Distinct().ToArray();
            var names = (await db.Query<(Guid Id, string Name)>("select id, display_name from iam.users where id = any(@owners)", new { owners }, ct)).ToDictionary(x => x.Id, x => x.Name);
            return Results.Ok(visible.Select(v =>
            {
                var r = v.Rule;
                var def = r.Def;
                return new
                {
                    r.Id, r.Name, r.Description, r.FormId, formTitle = r.FormId is { } f ? titles.GetValueOrDefault(f) : null, r.Enabled,
                    triggerType = r.TriggerType, triggerLabel = TriggerTypes.Labels.GetValueOrDefault(r.TriggerType, r.TriggerType),
                    schedule = def.Schedule is { } sc ? ScheduleCalc.Describe(sc) : null,
                    actions = r.Actions.OfType<JsonObject>().Select(a => Js.Str(a, "type")).ToArray(),
                    r.RunAs, ownerName = names.GetValueOrDefault(r.OwnerId), r.NextRunAt, r.LastError, r.LastErrorAt, r.UpdatedAt,
                    // the actions after a transition of the form's workflow: changed from the form designer only
                    r.WorkflowTransition,
                    stats = v.Perms.Has(Perm.ViewItems) ? stats.GetValueOrDefault(r.Id) ?? new JsonObject() : null,
                    permissions = new { manage = v.Perms.Has(Perm.ManageLists), viewRuns = v.Perms.Has(Perm.ViewItems) },
                };
            }));
        });

        g.MapGet("/rules/{id:guid}", async (Guid id, UserContext who, RuleStore store, Db db, CancellationToken ct) =>
        {
            var (rule, perms) = await store.Visible(who, id, Perm.None, ct);
            var formTitle = rule.FormId is { } f ? await db.Scalar<string?>("select title from forms.forms where id = @f", new { f }, ct) : null;
            var owner = await db.Scalar<string?>("select display_name from iam.users where id = @o", new { o = rule.OwnerId }, ct);
            return Results.Ok(RuleStore.Json(rule, perms, formTitle, owner));
        });

        g.MapPost("/rules", async (RuleInput input, UserContext who, RuleStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.Create(who, input, ct) }));

        g.MapPut("/rules/{id:guid}", async (Guid id, RuleInput input, UserContext who, RuleStore store, CancellationToken ct) =>
            Results.Ok(new { version = await store.Update(who, id, input, ct) }));

        g.MapPost("/rules/{id:guid}/enabled", async (Guid id, EnabledInput input, UserContext who, RuleStore store, CancellationToken ct) =>
        {
            await store.SetEnabled(who, id, input.Enabled, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/rules/{id:guid}", async (Guid id, UserContext who, RuleStore store, CancellationToken ct) =>
        {
            await store.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        // the builder's live check (nothing saved)
        g.MapPost("/rules/validate", async (ValidateInput input, UserContext who, RuleStore store, RuleValidator validator, CancellationToken ct) =>
        {
            var existing = input.RuleId is { } rid ? (await store.Visible(who, rid, Perm.ManageLists, ct)).Rule : null;
            var rule = input.Rule ?? throw ApiException.BadRequest("قاعده را بفرستید.");
            var (v, errors) = await validator.Validate(who, rule, existing, ct);
            return Results.Ok(new { valid = v is not null, errors });
        });

        // «آزمایش روی یک رکورد»: what the rule (as being edited) would do now — nothing is written or sent
        g.MapPost("/dry-run", async (DryRunInput input, UserContext who, RuleStore store, RuleValidator validator, RuleRunner runner, CancellationToken ct) =>
        {
            var existing = input.RuleId is { } rid ? (await store.Visible(who, rid, Perm.ManageLists, ct)).Rule : null;
            var rule = input.Rule ?? (existing is not null ? Input(existing) : throw ApiException.BadRequest("قاعده را بفرستید."));
            var (v, errors) = await validator.Validate(who, rule, existing, ct);
            if (v is null) return Results.Ok(new JsonObject { ["valid"] = false, ["errors"] = System.Text.Json.JsonSerializer.SerializeToNode(errors, Json.Options) });
            var result = await runner.DryRun(who, v, existing?.Id, input.RecordId, ct);
            result["valid"] = true;
            return Results.Ok(result);
        });

        // the record page's button: people who may edit the record start the rule (it runs as its own identity)
        g.MapPost("/rules/{id:guid}/run", async (Guid id, ManualRunInput input, UserContext who, RuleStore store, FormsBridge forms, Db db, RunQueue queue,
            SettingsService settings, AuditService audit, CancellationToken ct) =>
        {
            who.Require();
            var rule = await store.Get(id, ct) ?? throw ApiException.NotFound("قاعده پیدا نشد.");
            var row = await forms.Record(input.RecordId, null, lockRow: false, ct);
            var form = row is null ? null : await forms.Form(row.FormId, ct);
            if (row is null || form is null || row.DeletedAt is not null) throw ApiException.NotFound("رکورد پیدا نشد.");
            var current = await forms.Current(form, ct);
            if (!await forms.CanRead(who, form, current, row, null, ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
            if (rule.TriggerType != TriggerTypes.Manual || (rule.FormId is { } rf ? rf != row.FormId : rule.WorkspaceId != form.WorkspaceId))
                throw ApiException.BadRequest("این قاعده دکمه‌ای برای این رکورد ندارد.");
            if (!rule.Enabled) throw ApiException.BadRequest("این قاعده غیرفعال است.");
            if (form.WorkspaceArchivedAt is not null) throw WorkspaceGuard.Refusal(form.WorkspaceName);
            if (row.Status == "draft") throw ApiException.BadRequest("رکورد پیش‌نویس است؛ قاعده‌ها روی رکوردهای ثبت‌شده اجرا می‌شوند.");
            if (!await forms.CanEdit(who, form, current, row, null, ct)) throw ApiException.Forbidden("برای اجرای این دکمه اجازهٔ ویرایش رکورد لازم است.");
            var s = await settings.Get<AutomationSettings>(ct);
            if (!s.Enabled) throw ApiException.BadRequest("اتوماسیون در تنظیمات سامانه خاموش است.");
            RunQueue.Created? created = null;
            await db.Tx(async (c, tx) =>
            {
                await WorkspaceGuard.RequireWritable(tx, rule.WorkspaceId, ct);
                var refr = new RuleRef(rule.Id, rule.WorkspaceId, rule.FormId, rule.OwnerId, rule.RateLimit, rule.EnabledAt, rule.Def);
                created = await queue.Create(tx, new RunRequest(refr, form.Id, row.Id, "m:" + Guid.CreateVersion7(), TriggerTypes.Manual,
                    new JsonObject { ["manual"] = true }, who.Id, 1), s, new RunQueue.Counter(), ct);
                await audit.Write(who, "automation.rule_triggered", RuleStore.SecurableType, id.ToString(), new { record = row.Id, form = form.Key, row.Number }, rule.WorkspaceId, tx, ct);
            }, ct);
            if (created is null) throw ApiException.TooMany("سقف اجرای این قاعده برای این رکورد در این ساعت پر شده است.", 600);
            return Results.Ok(new { runId = created.RunId, queued = created.Queued });
        });
    }

    private static void MapRuns(RouteGroupBuilder g)
    {
        g.MapGet("/runs", async (Guid? workspaceId, Guid? ruleId, Guid? formId, Guid? recordId, string? status, DateTime? from, DateTime? to, int? page, int? pageSize,
            UserContext who, RunLog runs, CancellationToken ct) =>
        {
            if (workspaceId is null && ruleId is null && formId is null) throw ApiException.BadRequest("فضای کاری، فرم یا قاعده را مشخص کنید.");
            return Results.Ok(await runs.List(who, new RunFilter(workspaceId, ruleId, formId, recordId, status,
                // a time without a zone is Tehran's wall clock, not the server machine's
                from is { } f ? TehranClock.Instant(f) : null, to is { } t ? TehranClock.Instant(t) : null, page ?? 1, pageSize ?? 50), ct));
        });

        g.MapGet("/runs/{id:guid}", async (Guid id, UserContext who, RunLog runs, CancellationToken ct) => Results.Ok(await runs.One(who, id, ct)));

        // the record page: runs about the record or that touched it, and the manual buttons the person may press
        g.MapGet("/records/{rid:guid}/runs", async (Guid rid, UserContext who, RunLog runs, CancellationToken ct) => Results.Ok(await runs.ForRecord(who, rid, ct)));

        g.MapGet("/records/{rid:guid}/manual", async (Guid rid, UserContext who, FormsBridge forms, Db db, CancellationToken ct) =>
        {
            who.Require();
            var row = await forms.Record(rid, null, lockRow: false, ct);
            var form = row is null ? null : await forms.Form(row.FormId, ct);
            if (row is null || form is null) throw ApiException.NotFound("رکورد پیدا نشد.");
            var current = await forms.Current(form, ct);
            if (!await forms.CanRead(who, form, current, row, null, ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
            // a record of an archived workspace has no buttons: it is read-only until the workspace is restored
            if (row.DeletedAt is not null || row.Status == "draft" || form.WorkspaceArchivedAt is not null || !await forms.CanEdit(who, form, current, row, null, ct))
                return Results.Ok(Array.Empty<object>());
            var rules = await db.Query<RuleRow>($"""
                select {RuleRow.Columns} from auto.rules r
                where r.deleted_at is null and r.enabled and r.trigger_type = 'manual'
                  and (r.form_id = @formId or (r.form_id is null and r.workspace_id = @ws))
                order by r.name
                """, new { formId = form.Id, ws = form.WorkspaceId }, ct);
            return Results.Ok(rules.Select(r => new { r.Id, r.Name, r.Description, label = r.Def.Label ?? r.Name }));
        });
    }
}
