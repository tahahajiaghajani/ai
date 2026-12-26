using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Resources;
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Bpm.Api;

public sealed record StartRequest(JsonObject? Data, string? BusinessKey, Guid? DraftId);
/// <param name="ProcessId">The process being designed; else <paramref name="WorkspaceId"/>, the workspace it is to be made in.</param>
public sealed record GenerateRequest(string? Description, string? Name, Guid? WorkspaceId = null, Guid? ProcessId = null);
public sealed record MessageRequest(string Name, string? CorrelationKey, string? BusinessKey, JsonObject? Variables);
public sealed record SignalRequest(string Name, JsonObject? Variables);
public sealed record ReasonRequest(string? Reason);
public sealed record VariablesRequest(JsonObject? Set, string[]? Remove);
public sealed record CommentRequest(string Body, Guid? TaskId);
public sealed record AttachRequest(Guid[] BlobIds, Guid? TaskId);
public sealed record DraftRequest(Guid ProcessId, string? Title, JsonObject? Data);
public sealed record DelegationRequest(Guid ToUserId, DateTime? ValidFrom, DateTime? ValidTo, string? Reason, string[]? Processes);
public sealed record DecisionTestRequest(JsonNode? Definition, JsonObject? Inputs);

/// <summary>/api/processes — definitions, drafts, lint, publish, versions, start, simple and AI designers, messages and signals.</summary>
public static class ProcessEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/processes", "processes");

        g.MapGet("/", async (Guid? workspaceId, string? q, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            // the processes of archived workspaces only in their own workspace's list (read-only there)
            var rows = await db.Query<ProcessRow>($"""
                select {ProcessRow.Columns} from bpm.processes p
                where deleted_at is null
                  and (@workspaceId::uuid is null and not exists (select 1 from core.workspaces w where w.id = p.workspace_id and w.archived_at is not null)
                       or workspace_id = @workspaceId)
                  and (@q::text is null or core.fa_normalize(name || ' ' || key || ' ' || coalesce(category, '')) like '%' || core.fa_normalize(@q) || '%')
                order by category nulls last, name
                """, new { workspaceId, q }, ct);
            var result = new List<object>();
            foreach (var p in rows)
            {
                var perms = await access.Effective(who, p.SecurableId, ct);
                if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.StartProcess)) continue;
                var active = perms.Has(Perm.MonitorInstances)
                    ? await db.Scalar<long>("select count(*) from bpm.instances where process_id = @id and status = 'active'", new { id = p.Id }, ct) : (long?)null;
                result.Add(new
                {
                    p.Id, p.WorkspaceId, p.SecurableId, p.Key, p.Name, p.Description, p.Category, p.Icon, p.Status, p.CurrentVersion, p.UpdatedAt,
                    permissions = Perms.Codes(perms), activeInstances = active,
                });
            }
            return Results.Ok(result);
        });

        g.MapGet("/startable", async (UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            var rows = await db.Query<ProcessRow>($"""
                select {string.Join(", ", ProcessRow.Columns.Split(", ").Select(c => "p." + c))} from bpm.processes p
                join core.workspaces w on w.id = p.workspace_id and w.archived_at is null
                where p.deleted_at is null and p.status = 'published' order by p.category nulls last, p.name
                """, ct: ct);
            var result = new List<object>();
            foreach (var p in rows)
                if (await access.Has(who, p.SecurableId, Perm.StartProcess, ct))
                    result.Add(new { p.Id, p.Key, p.Name, p.Description, p.Category, p.Icon, p.WorkspaceId });
            return Results.Ok(result);
        });

        g.MapPost("/", async (ProcessInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
            Results.Ok(new { id = await defs.Create(who, input, ct) }));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ProcessDefinitions defs, AccessService access, Db db, CancellationToken ct) =>
        {
            var p = await defs.Visible(who, id, Perm.BrowseStructure, ct);
            var perms = await access.Effective(who, p.SecurableId, ct);
            var versions = await db.Rows("""
                select v.version, v.published_at, v.note, u.display_name as published_by_name,
                       (select count(*) from bpm.instances i where i.version_id = v.id and i.status = 'active') as active_instances
                from bpm.process_versions v left join iam.users u on u.id = v.published_by where v.process_id = @id order by v.version desc
                """, new { id }, ct);
            var design = perms.Has(Perm.DesignProcess);
            return Results.Ok(new
            {
                p.Id, p.WorkspaceId, p.SecurableId, p.Key, p.Name, p.Description, p.Category, p.Icon, p.Status, p.CurrentVersion, p.Settings,
                p.CreatedAt, p.UpdatedAt, p.DraftUpdatedAt, draftXml = design ? p.DraftXml : null, versions, permissions = Perms.Codes(perms),
            });
        });

        g.MapPut("/{id:guid}", async (Guid id, ProcessInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            await defs.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            await defs.Archive(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPut("/{id:guid}/draft", async (Guid id, DraftInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            var lint = await defs.SaveDraft(who, id, input.Xml, ct);
            return Results.Ok(new { ok = true, issues = lint.Issues, canPublish = lint.CanPublish });
        });

        g.MapPost("/{id:guid}/lint", async (Guid id, PublishInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            var lint = await defs.Lint(who, id, input.Xml, ct);
            return Results.Ok(new { issues = lint.Issues, canPublish = lint.CanPublish });
        });

        g.MapPost("/{id:guid}/publish", async (Guid id, PublishInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            var r = await defs.Publish(who, id, input, ct);
            return Results.Ok(new { version = r.Version, warnings = r.Warnings });
        });

        g.MapGet("/{id:guid}/versions/{version:int}", async (Guid id, int version, UserContext who, ProcessDefinitions defs, AccessService access, Db db, CancellationToken ct) =>
        {
            var p = await defs.Visible(who, id, Perm.BrowseStructure, ct);
            var row = await db.Row("""
                select v.id, v.version, v.bpmn_xml as xml, v.published_at, v.note, u.display_name as published_by_name
                from bpm.process_versions v left join iam.users u on u.id = v.published_by where v.process_id = @id and v.version = @version
                """, new { id, version }, ct) ?? throw ApiException.NotFound("نسخه پیدا نشد.");
            // connector settings (URLs, headers, envelopes), scripts and conditions are for designers only
            row["xml"] = await ProcessQueries.XmlFor(who, access, p, row["id"]!.GetValue<Guid>(), row["xml"]?.GetValue<string>() ?? "", ct);
            return Results.Ok(row);
        });

        // start page: start form and what the person may do
        g.MapGet("/{id:guid}/start", async (Guid id, UserContext who, ProcessDefinitions defs, ModelCache models, Db db, IServiceProvider sp, CancellationToken ct) =>
        {
            var p = await defs.Visible(who, id, Perm.StartProcess, ct);
            if (p.CurrentVersion is null || p.Status != "published") throw ApiException.BadRequest("این فرایند هنوز منتشر نشده است.");
            var versionId = await db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id and version = @v", new { id, v = p.CurrentVersion }, ct);
            var model = await models.Get(versionId, ct: ct);
            var start = model.NoneStarts(null).FirstOrDefault();
            object? form = null;
            if (start?.Obj("form") is { } f && f["key"].S() is { } key)
            {
                var forms = sp.GetService<IFormRecords>();
                var def = forms is null ? null : await forms.GetFormByKey(key, f["version"].I(), ct);
                var states = ProcessEngine.EffectiveStates(start.Obj("fieldStates"), start.Str("defaultFieldState"), def is null ? null : forms!.Fields(def.Schema));
                form = new { formId = def?.Id, formKey = key, version = def?.Version ?? f["version"].I(), schema = def?.Schema, fieldStates = ProcessEngine.StatesJson(states), available = def is not null || forms is null };
            }
            return Results.Ok(new { p.Id, p.Key, p.Name, p.Description, version = p.CurrentVersion, canStart = start is not null, form, businessKey = model.Config["businessKeyLabel"].S() });
        });

        g.MapPost("/{id:guid}/start", async (Guid id, StartRequest input, UserContext who, ProcessDefinitions defs, ProcessEngine engine, CancellationToken ct) =>
        {
            var p = await defs.Visible(who, id, Perm.StartProcess, ct);
            var r = await engine.Start(who, p, new StartInput(input.Data, input.BusinessKey, input.DraftId), ct);
            return Results.Ok(r);
        });

        // simple designer: an approval chain → BPMN (not saved; the designer saves it as the draft)
        g.MapPost("/simple", (ApprovalChainInput input, ExpressionEngine expressions) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام فرایند لازم است."] });
            if (input.Steps.Count == 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["steps"] = ["دست‌کم یک مرحله لازم است."] });
            foreach (var s in input.Steps)
                if (!string.IsNullOrWhiteSpace(s.Condition) && expressions.SyntaxError(s.Condition) is { } err)
                    throw ApiException.Validation(new Dictionary<string, string[]> { ["steps"] = [$"شرط مرحلهٔ «{s.Name}»: {err}"] });
            return Results.Ok(new { xml = BpmnWriter.Write(BpmnWriter.ApprovalChain(input)) });
        });

        g.MapPost("/ai/generate", async (GenerateRequest input, UserContext who, ProcessAi ai, CancellationToken ct) =>
            Results.Ok(await ai.Generate(who, input.Description, input.Name, input.WorkspaceId, input.ProcessId, ct))).RequireRateLimiting(HeavyWork.Drafts);

        g.MapPost("/messages", async (MessageRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.BadRequest("نام پیام لازم است.");
            var r = await engine.CorrelateMessage(who, input.Name.Trim(), input.CorrelationKey, input.Variables, input.BusinessKey, ct);
            if (r.Status == "none") throw ApiException.NotFound("هیچ پرونده‌ای منتظر این پیام نیست و فرایندی با آن آغاز نمی‌شود.");
            return Results.Ok(r);
        });

        g.MapPost("/signals", async (SignalRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.BadRequest("نام سیگنال لازم است.");
            return Results.Ok(new { delivered = await engine.BroadcastSignal(who, input.Name.Trim(), input.Variables, ct) });
        });

        // fields of a form (field-state matrix, condition builder) through the forms module's contract
        g.MapGet("/forms/{key}/fields", async (string key, int? version, UserContext who, AccessService access, IServiceProvider sp, CancellationToken ct) =>
        {
            var forms = sp.GetService<IFormRecords>();
            if (forms is null) return Results.Ok(new { available = false, fields = Array.Empty<object>() });
            var def = await forms.GetFormByKey(key, version, ct) ?? throw ApiException.NotFound("فرم پیدا نشد یا منتشر نشده است.");
            // trimmed like /api/forms/by-key: a form the person may not browse does not exist for them
            if (!(await access.Effective(who, def.SecurableId, ct)).Has(Perm.BrowseStructure)) throw ApiException.NotFound("فرم پیدا نشد یا منتشر نشده است.");
            return Results.Ok(new
            {
                available = true, formId = def.Id, def.Title, def.Version,
                fields = forms.Fields(def.Schema).Select(f => new { f.Key, f.Label, f.Type, f.Sensitive, options = f.Options.Select(o => new { value = o.Value, label = o.Label }) }),
            });
        });

        g.MapGet("/reference", async (Guid? workspaceId, UserContext who, Db db, AccessService access, Connectors.ConnectionStore connectionStore, CancellationToken ct) =>
        {
            // pickers of the properties panel: roles, decision tables and processes (for call activities) — the tables and
            // processes trimmed exactly like their lists (/api/decisions, /api/processes); a model's tables are those of its
            // workspace, so the designer asks with the process's workspace
            var roles = await db.Rows("select id, code, name from iam.roles order by name", ct: ct);
            var decisions = new List<object>();
            foreach (var d in await db.Query<(Guid Id, string Key, string Name, Guid? WsSecurable)>("""
                select d.id, d.key, d.name, w.securable_id from bpm.decisions d left join core.workspaces w on w.id = d.workspace_id
                where d.deleted_at is null and (@workspaceId::uuid is null or d.workspace_id = @workspaceId) order by d.name
                """, new { workspaceId }, ct))
            {
                var perms = d.WsSecurable is { } s ? await access.Effective(who, s, ct) : Perm.None;
                if (perms.Has(Perm.BrowseStructure) || perms.Has(Perm.DesignProcess)) decisions.Add(new { d.Id, d.Key, d.Name });
            }
            var processes = new List<object>();
            foreach (var p in await db.Query<(Guid Id, string Key, string Name, int? CurrentVersion, Guid SecurableId)>("""
                select id, key, name, current_version, securable_id from bpm.processes where deleted_at is null and status = 'published' order by name
                """, ct: ct))
            {
                var perms = await access.Effective(who, p.SecurableId, ct);
                if (perms.Has(Perm.BrowseStructure) || perms.Has(Perm.StartProcess)) processes.Add(new { p.Id, p.Key, p.Name, p.CurrentVersion });
            }
            var unitKinds = await db.Rows("select distinct kind from iam.org_units where deleted_at is null order by kind", ct: ct);
            // the connections the person may put in a model: names and destinations, never a secret
            var connections = (await connectionStore.List(who, usableOnly: true, ct)).Select(c => new
            {
                name = c["name"]!.GetValue<string>(), title = c["title"]!.GetValue<string>(), baseUrl = c["baseUrl"]!.GetValue<string>(),
                values = c["values"]!.AsArray().Select(v => v!["name"]!.GetValue<string>()),
            });
            // the skills catalogue for skill-based assignment (names only: who holds them is the administrators' to see)
            var skills = await db.Rows("select id, code, name, category from iam.skills where deleted_at is null order by category nulls last, name", ct: ct);
            return Results.Ok(new { roles, decisions, processes, unitKinds, connections, skills });
        });
    }
}

/// <summary>/api/instances — case lists (trimmed), details, admin actions, comments, files, AI summary.</summary>
public static class InstanceEndpoints
{
    private static async Task<(InstanceRow I, ProcessRow P)> Managed(UserContext who, Guid id, ProcessQueries queries, CancellationToken ct)
    {
        var (i, p, rights) = await queries.Instance(who, id, ct);
        if (!rights.Manage) throw ProcessQueries.ManageRefusal(rights);
        return (i, p);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/instances", "instances");

        g.MapGet("/", async ([AsParameters] InstanceQuery q, UserContext who, ProcessQueries queries, CancellationToken ct) =>
            Results.Ok(await queries.Instances(who, q, ct)));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ProcessQueries queries, CancellationToken ct) =>
            Results.Ok(await queries.InstanceDetail(who, id, ct)));

        g.MapGet("/{id:guid}/minutes/{minutesId:guid}", async (Guid id, Guid minutesId, UserContext who, ProcessQueries queries, CancellationToken ct) =>
            Results.Ok(await queries.Minutes(who, id, minutesId, ct)));

        g.MapPost("/{id:guid}/cancel", async (Guid id, ReasonRequest input, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            await engine.Cancel(who, id, input.Reason, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/suspend", async (Guid id, ReasonRequest input, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            await engine.Suspend(who, id, input.Reason, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/resume", async (Guid id, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            await engine.Resume(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/retry", async (Guid id, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            return Results.Ok(new { retried = await engine.RetryIncidents(who, id, null, ct) });
        });

        g.MapPost("/{id:guid}/incidents/{incidentId:guid}/retry", async (Guid id, Guid incidentId, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            return Results.Ok(new { retried = await engine.RetryIncidents(who, id, incidentId, ct) });
        });

        g.MapPut("/{id:guid}/variables", async (Guid id, VariablesRequest input, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            await engine.SetVariables(who, id, input.Set, input.Remove, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/migrate", async (Guid id, MigrationInput input, UserContext who, ProcessQueries queries, ProcessEngine engine, CancellationToken ct) =>
        {
            await Managed(who, id, queries, ct);
            return Results.Ok(await engine.Migrate(who, id, input, ct));
        });

        g.MapPost("/{id:guid}/comments", async (Guid id, CommentRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
        {
            await engine.Comment(who, id, input.TaskId, input.Body, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/attachments", async (Guid id, AttachRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
            Results.Ok(new { attached = await engine.Attach(who, id, input.TaskId, input.BlobIds, ct) }));

        g.MapPost("/{id:guid}/ai/summary", async (Guid id, UserContext who, ProcessAi ai, CancellationToken ct) =>
            Results.Ok(await ai.Summarize(who, id, ct)));

        // unique permissions for one case: creates its securable (child of the process) on first use
        g.MapPost("/{id:guid}/securable", async (Guid id, UserContext who, ProcessQueries queries, AccessService access, Securables securables, Db db, AuditService audit, CancellationToken ct) =>
        {
            var (i, p, rights) = await queries.Instance(who, id, ct);
            // a person an open step of the case is about manages its permissions no more than the case (Rights.Subject)
            if (rights.Subject) throw ProcessQueries.ManageRefusal(rights);
            if (i.SecurableId is { } existing) return Results.Ok(new { securableId = existing });
            await access.Demand(who, p.SecurableId, Perm.ManagePermissions, ct);
            Guid sid = default;
            await db.Tx(async (c, tx) =>
            {
                sid = await securables.Create(tx, "instance", p.SecurableId, $"پروندهٔ {i.Number}", i.InitiatorId, p.WorkspaceId, ct: ct);
                await c.ExecuteAsync(tx.Cmd("update bpm.instances set securable_id = @sid where id = @id and securable_id is null", new { sid, id }, ct));
                await audit.Write(who, "process.instance_securable", "instance", id.ToString(), new { i.Number }, p.WorkspaceId, tx, ct);
            }, ct);
            access.InvalidateSecurables();
            return Results.Ok(new { securableId = sid });
        });
    }
}

/// <summary>/api/tasks — task detail (form schema, field states, data) and kartable actions.</summary>
public static class TaskEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/tasks", "tasks");
        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ProcessQueries queries, CancellationToken ct) => Results.Ok(await queries.TaskDetail(who, id, ct)));
        g.MapPost("/{id:guid}/complete", async (Guid id, CompleteInput input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
            Results.Ok(await engine.Complete(who, id, input, ct)));
        g.MapPost("/{id:guid}/claim", async (Guid id, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Claim(who, id, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/unclaim", async (Guid id, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Unclaim(who, id, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/forward", async (Guid id, ForwardInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Forward(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/cc", async (Guid id, CcInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Cc(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/delegate", async (Guid id, ForwardInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.DelegateTask(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/return", async (Guid id, ReturnInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Return(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/request-info", async (Guid id, InfoInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.RequestInfo(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/cancel-info", async (Guid id, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.CancelInfo(who, id, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/draft", async (Guid id, JsonObject data, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.SaveDraft(who, id, data, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/reassign", async (Guid id, ReassignInput input, UserContext who, ProcessEngine engine, CancellationToken ct) => { await engine.Reassign(who, id, input, ct); return Results.Ok(new { ok = true }); });
        g.MapPost("/{id:guid}/comments", async (Guid id, CommentRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
        {
            await engine.Comment(who, await engine.InstanceOfTask(id, ct), id, input.Body, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/attachments", async (Guid id, AttachRequest input, UserContext who, ProcessEngine engine, CancellationToken ct) =>
            Results.Ok(new { attached = await engine.Attach(who, await engine.InstanceOfTask(id, ct), id, input.BlobIds, ct) }));
        g.MapGet("/{id:guid}/suggest-assignee", async (Guid id, UserContext who, ProcessAi ai, CancellationToken ct) => Results.Ok(await ai.SuggestAssignees(who, id, ct)));
    }
}

/// <summary>/api/kartable — folders with counts, group queues, start drafts, CC copies, personal delegations, home widget.</summary>
public static class KartableEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/kartable", "kartable");

        g.MapGet("/", async ([AsParameters] KartableQuery q, UserContext who, ProcessQueries queries, CancellationToken ct) => Results.Ok(await queries.Kartable(who, q, ct)));
        g.MapGet("/counts", async (UserContext who, ProcessQueries queries, CancellationToken ct) => Results.Ok(await queries.Counts(who, ct)));

        g.MapGet("/home", async (UserContext who, ProcessQueries queries, CancellationToken ct) => Results.Ok(new
        {
            counts = await queries.Counts(who, ct),
            tasks = await queries.Kartable(who, new KartableQuery("current", null, null, null, null, null, 1, 6), ct),
        }));

        g.MapPost("/cc/{id:guid}/read", async (Guid id, UserContext who, Db db, CancellationToken ct) =>
        {
            await db.Exec("update bpm.task_cc set read_at = now() where id = @id and user_id = @me and read_at is null", new { id, me = who.Require().Id }, ct);
            return Results.Ok(new { ok = true });
        });

        // start-form drafts
        g.MapGet("/drafts/{id:guid}", async (Guid id, UserContext who, Db db, CancellationToken ct) =>
            Results.Ok(await db.Row("select id, process_id, title, data, created_at, updated_at from bpm.drafts where id = @id and user_id = @me", new { id, me = who.Require().Id }, ct)
                ?? throw ApiException.NotFound("پیش‌نویس پیدا نشد.")));
        g.MapPost("/drafts", async (DraftRequest input, UserContext who, Db db, ProcessDefinitions defs, CancellationToken ct) =>
        {
            var p = await defs.Visible(who, input.ProcessId, Perm.StartProcess, ct);
            var id = Uuid7.New();
            await db.Exec("insert into bpm.drafts (id, process_id, user_id, title, data) values (@id, @pid, @me, @title, @data)",
                new { id, pid = p.Id, me = who.Require().Id, title = input.Title, data = new Jsonb(input.Data ?? []) }, ct);
            return Results.Ok(new { id });
        });
        g.MapPut("/drafts/{id:guid}", async (Guid id, DraftRequest input, UserContext who, Db db, CancellationToken ct) =>
        {
            var n = await db.Exec("update bpm.drafts set title = @title, data = @data, updated_at = now() where id = @id and user_id = @me",
                new { id, me = who.Require().Id, title = input.Title, data = new Jsonb(input.Data ?? []) }, ct);
            if (n == 0) throw ApiException.NotFound("پیش‌نویس پیدا نشد.");
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/drafts/{id:guid}", async (Guid id, UserContext who, Db db, CancellationToken ct) =>
        {
            await db.Exec("delete from bpm.drafts where id = @id and user_id = @me", new { id, me = who.Require().Id }, ct);
            return Results.Ok(new { ok = true });
        });

        // personal out-of-office delegations («جانشین»)
        g.MapGet("/delegations", async (UserContext who, Db db, CancellationToken ct) =>
        {
            var me = who.Require().Id;
            return Results.Ok(await db.Rows("""
                select d.id, d.from_user, fu.display_name as from_name, d.to_user, tu.display_name as to_name, d.scope, d.valid_from, d.valid_to, d.reason,
                       d.revoked_at, (d.revoked_at is null and d.valid_from <= now() and d.valid_to > now()) as active
                from iam.delegations d join iam.users fu on fu.id = d.from_user join iam.users tu on tu.id = d.to_user
                where (d.from_user = @me or d.to_user = @me) and d.valid_to > now() - interval '90 days'
                order by d.valid_from desc
                """, new { me }, ct));
        });
        // recorded and revoked like the account page's (DelegationService): one delegate per scope and time, at most a
        // year, processes that exist (named here by key), nothing passed on to whoever recorded a delegation on someone's
        // behalf, the delegate notified
        g.MapPost("/delegations", async (DelegationRequest input, UserContext who, Raval.Modules.Identity.DelegationService delegations, CancellationToken ct) =>
        {
            var scope = input.Processes is { Length: > 0 } procs
                ? new JsonObject { ["processes"] = new JsonArray(procs.Select(x => (JsonNode?)x).ToArray()) }
                : new JsonObject { ["all"] = true };
            var id = await delegations.Create(who, new Raval.Modules.Identity.DelegationInput(null, input.ToUserId, input.ValidFrom, input.ValidTo, scope, input.Reason),
                admin: false, ct);
            return Results.Ok(new { id });
        });
        g.MapDelete("/delegations/{id:guid}", async (Guid id, UserContext who, Raval.Modules.Identity.DelegationService delegations, CancellationToken ct) =>
        {
            await delegations.Revoke(who, id, admin: false, ct);
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>/api/decisions — decision tables (DMN): CRUD, versions, test.</summary>
public static class DecisionEndpoints
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/decisions", "decisions");

        g.MapGet("/", async (Guid? workspaceId, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            var rows = await db.Query<(Guid Id, Guid? WorkspaceId, string Key, string Name, string? Description, int Version, DateTime UpdatedAt, Guid? WsSecurable,
                bool HasDraft)>("""
                select d.id, d.workspace_id, d.key, d.name, d.description, d.version, d.updated_at, w.securable_id, d.draft is not null
                from bpm.decisions d left join core.workspaces w on w.id = d.workspace_id
                where d.deleted_at is null and (@workspaceId::uuid is null and w.archived_at is null or d.workspace_id = @workspaceId) order by d.name
                """, new { workspaceId }, ct);
            // the tables of an archived workspace only in its own list, read-only
            var frozen = workspaceId is { } wid && await WorkspaceGuard.ArchivedName(db, wid, ct) is not null;
            var result = new List<object>();
            foreach (var r in rows)
            {
                var perms = r.WsSecurable is { } s ? await access.Effective(who, s, ct) : Perm.None;
                if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.DesignProcess)) continue;
                result.Add(new { r.Id, r.WorkspaceId, r.Key, r.Name, r.Description, r.Version, r.UpdatedAt, r.HasDraft, canEdit = !frozen && perms.Has(Perm.DesignProcess) });
            }
            return Results.Ok(result);
        });

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            // version and definition are the published table (what processes take); draft the saved edit not published yet
            var row = await db.Row("""
                select d.id, d.workspace_id, d.key, d.name, d.description, d.version, d.definition, d.updated_at, w.securable_id as workspace_securable,
                       coalesce(w.archived_at is not null, false) as workspace_archived,
                       d.draft, d.draft_note, d.draft_saved_at, u.display_name as draft_saved_by_name
                from bpm.decisions d left join core.workspaces w on w.id = d.workspace_id left join iam.users u on u.id = d.draft_saved_by
                where d.id = @id and d.deleted_at is null
                """, new { id }, ct) ?? throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            var ws = row["workspaceSecurable"]?.GetValue<Guid>();
            var perms = ws is { } s ? await access.Effective(who, s, ct) : Perm.None;
            if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.DesignProcess)) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            // a table of an archived workspace is read-only until it is restored
            row["canEdit"] = perms.Has(Perm.DesignProcess) && row["workspaceArchived"]?.GetValue<bool>() != true;
            // the process versions that decide with the table and with which of its versions (pinned when each was
            // published), trimmed like the process list
            var usedBy = new JsonArray();
            foreach (var u in await db.Query<(Guid ProcessId, string ProcessName, int ProcessVersion, int DecisionVersion, bool Current, Guid SecurableId)>("""
                select p.id, p.name, v.version, pd.decision_version, coalesce(v.version = p.current_version, false), p.securable_id
                from bpm.process_decisions pd join bpm.process_versions v on v.id = pd.version_id join bpm.processes p on p.id = v.process_id
                where pd.decision_id = @id and p.deleted_at is null order by p.name, v.version
                """, new { id }, ct))
            {
                var pp = await access.Effective(who, u.SecurableId, ct);
                if (!pp.Has(Perm.BrowseStructure) && !pp.Has(Perm.DesignProcess)) continue;
                usedBy.Add(new JsonObject
                {
                    ["processId"] = u.ProcessId, ["processName"] = u.ProcessName, ["processVersion"] = u.ProcessVersion,
                    ["decisionVersion"] = u.DecisionVersion, ["current"] = u.Current,
                });
            }
            row["usedBy"] = usedBy;
            return Results.Ok(row);
        });

        g.MapGet("/{id:guid}/versions", async (Guid id, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            await Readable(id, who, db, access, ct);
            return Results.Ok(await db.Rows("""
                select v.version, v.saved_at, v.note, u.display_name as saved_by_name from bpm.decision_versions v left join iam.users u on u.id = v.saved_by
                where v.decision_id = @id order by v.version desc
                """, new { id }, ct));
        });

        g.MapPost("/", async (DecisionInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
            Results.Ok(new { id = await defs.CreateDecision(who, input, ct) }));

        // saves the table's draft: version stays the published one until the draft is published
        g.MapPut("/{id:guid}", async (Guid id, DecisionInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            var saved = await defs.UpdateDecision(who, id, input, ct);
            return Results.Ok(new { version = saved.Version, draft = saved.Draft });
        });

        // the draft becomes the table's next version, which processes take from their next publish on
        g.MapPost("/{id:guid}/publish", async (Guid id, DecisionPublishInput input, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
            Results.Ok(new { version = await defs.PublishDecision(who, id, input, ct) }));

        g.MapDelete("/{id:guid}/draft", async (Guid id, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
        {
            await defs.DiscardDecisionDraft(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        // keptFor: the older process versions the table is kept for (they go on deciding with it)
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, ProcessDefinitions defs, CancellationToken ct) =>
            Results.Ok(new { ok = true, keptFor = (await defs.DeleteDecision(who, id, ct)).KeptFor }));

        // evaluate a table (unsaved from the editor, or a saved one at its published version) with sample inputs
        g.MapPost("/test", (DecisionTestRequest input, ProcessDefinitions defs, ExpressionEngine expressions) =>
            Results.Ok(Test(input.Definition ?? throw ApiException.BadRequest("جدول تصمیم ارسال نشده است."), input.Inputs, defs, expressions)));

        g.MapPost("/{id:guid}/test", async (Guid id, DecisionTestRequest input, UserContext who, Db db, AccessService access, ProcessDefinitions defs, ExpressionEngine expressions, CancellationToken ct) =>
        {
            await Readable(id, who, db, access, ct);
            var json = await db.Scalar<string?>("select definition::text from bpm.decisions where id = @id and deleted_at is null", new { id }, ct)
                ?? throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            return Results.Ok(Test(JsonNode.Parse(json)!, input.Inputs, defs, expressions));
        });
    }

    /// <summary>A saved table is readable with browse or design rights on its workspace (otherwise it does not exist for the
    /// caller); a deleted one exists for nobody (it is kept only for the process versions that decide with it).</summary>
    private static async Task Readable(Guid id, UserContext who, Db db, AccessService access, CancellationToken ct)
    {
        var ws = await db.Scalar<Guid?>("""
            select w.securable_id from bpm.decisions d left join core.workspaces w on w.id = d.workspace_id where d.id = @id and d.deleted_at is null
            """, new { id }, ct);
        var perms = ws is { } s ? await access.Effective(who, s, ct) : Perm.None;
        if (!perms.Has(Perm.BrowseStructure) && !perms.Has(Perm.DesignProcess)) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
    }

    private static object Test(JsonNode definition, JsonObject? inputs, ProcessDefinitions defs, ExpressionEngine expressions)
    {
        var errors = defs.ValidateDecision(definition);
        if (errors.Count > 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errors] });
        var vars = new Dictionary<string, JsonNode?>();
        foreach (var (k, v) in inputs ?? []) vars[k] = v;
        var r = DecisionEngine.Evaluate(DecisionDefinition.From(definition), vars, expressions);
        return new { result = r.Value, matchedRules = r.MatchedRules.Select(i => i + 1), outputs = r.Outputs, hitPolicy = r.HitPolicy };
    }
}
