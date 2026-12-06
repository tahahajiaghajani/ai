using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Bpm.Api;

public sealed record ProcessInput(Guid? WorkspaceId, string Key, string Name, string? Description, string? Category, string? Icon, JsonObject? Settings);
public sealed record DraftInput(string Xml);
public sealed record PublishInput(string? Xml, string? Note);
public sealed record DecisionInput(Guid? WorkspaceId, string Key, string Name, string? Description, JsonNode Definition, string? Note);
public sealed record DecisionPublishInput(string? Note);

/// <summary>Forms, decision tables and processes as the linter sees them. Decision tables are those of the model's
/// workspace (<paramref name="workspaceId"/>; null only where no process is involved, as for a generated draft).</summary>
public sealed class DbReferenceChecker(Db db, IFormRecords? forms, Guid? workspaceId = null) : IReferenceChecker
{
    public bool FormsAvailable => forms is not null;

    public async Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct)
    {
        if (forms is null) return null;
        var def = await forms.GetFormByKey(key, version, ct);
        return def is null ? null : forms.Fields(def.Schema).Select(f => f.Key).ToHashSet();
    }

    public async Task<bool> DecisionExists(string key, CancellationToken ct) =>
        await db.Scalar<bool>("""
            select exists(select 1 from bpm.decisions where key = @key and deleted_at is null and (@workspaceId::uuid is null or workspace_id = @workspaceId))
            """, new { key, workspaceId }, ct);

    public async Task<int[]?> ProcessVersions(string key, CancellationToken ct)
    {
        var id = await db.Scalar<Guid?>("select id from bpm.processes where key = @key and deleted_at is null", new { key }, ct);
        if (id is null) return null;
        return (await db.Query<int>("select version from bpm.process_versions where process_id = @id order by version", new { id }, ct)).ToArray();
    }

    public async Task<ConnectionRef?> Connection(string name, CancellationToken ct)
    {
        var row = await db.One<(string? Name, string BaseUrl, string? Values)>(
            "select name, base_url, (secrets->'values')::text from bpm.connections where name = @name and deleted_at is null", new { name }, ct);
        if (row.Name is null) return null;
        var values = row.Values is null ? [] : (JsonNode.Parse(row.Values) as JsonObject ?? []).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal);
        return new ConnectionRef(row.Name, row.BaseUrl, values);
    }
}

/// <summary>Process definitions: create, edit, draft BPMN, lint, publish versions; decision tables.</summary>
public sealed partial class ProcessDefinitions(Db db, AccessService access, Securables securables, AuditService audit, ExpressionEngine expressions,
    ProcessEngine engine, Connectors.ConnectionStore connections, IServiceProvider services)
{
    public IReferenceChecker References => new DbReferenceChecker(db, services.GetService<IFormRecords>());

    /// <summary>The references of a model of this workspace (its decision tables are the workspace's).</summary>
    public IReferenceChecker ReferencesIn(Guid workspaceId) => new DbReferenceChecker(db, services.GetService<IFormRecords>(), workspaceId);

    [GeneratedRegex("^[a-z][a-z0-9_-]{1,60}$")]
    private static partial Regex KeyPattern();

    public async Task<ProcessRow> Get(Guid id, CancellationToken ct) =>
        await db.One<ProcessRow>($"select {ProcessRow.Columns}, draft_xml from bpm.processes where id = @id and deleted_at is null", new { id }, ct)
        ?? throw ApiException.NotFound("فرایند پیدا نشد.");

    public async Task<ProcessRow> Visible(UserContext who, Guid id, Perm perm, CancellationToken ct)
    {
        var p = await Get(id, ct);
        var mine = await access.Effective(who, p.SecurableId, ct);
        if (!mine.Has(Perm.BrowseStructure) && !mine.Has(perm)) throw ApiException.NotFound("فرایند پیدا نشد.");
        if (!mine.Has(perm)) throw AccessService.Refusal(p.SecurableId);
        return p;
    }

    /// <summary>Refuses design in an archived workspace (<see cref="WorkspaceGuard"/>) before the lint and other heavy work;
    /// the write asks again inside its transaction.</summary>
    private async Task RequireWritable(Guid workspaceId, CancellationToken ct)
    {
        if (await WorkspaceGuard.ArchivedName(db, workspaceId, ct) is { } name) throw WorkspaceGuard.Refusal(name);
    }

    private static void Validate(ProcessInput i)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(i.Name)) errors["name"] = ["نام فرایند لازم است."];
        if (string.IsNullOrWhiteSpace(i.Key) || !KeyPattern().IsMatch(i.Key)) errors["key"] = ["کلید باید با حرف کوچک لاتین شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    public async Task<Guid> Create(UserContext who, ProcessInput input, CancellationToken ct)
    {
        Validate(input);
        var ws = await db.One<(Guid Id, Guid SecurableId, string Name, bool Archived)>(
            "select id, securable_id, name, archived_at is not null from core.workspaces where id = @id", new { id = input.WorkspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.BadRequest("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.DesignProcess, ct, "برای ساخت فرایند در این فضای کاری دسترسی طراحی فرایند لازم است.");
        if (ws.Archived) throw WorkspaceGuard.Refusal(ws.Name);
        if (await db.Scalar<bool>("select exists(select 1 from bpm.processes where key = @Key and deleted_at is null)", input, ct))
            throw ApiException.Conflict("فرایندی با این کلید وجود دارد.", "duplicate");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, ws.Id, ct);
            var sid = await securables.Create(tx, "process", ws.SecurableId, input.Name.Trim(), who.Id, ws.Id, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, description, category, icon, status, draft_xml, settings, created_by, draft_updated_at, draft_updated_by)
                values (@id, @ws, @sid, @key, @name, @Description, @Category, @Icon, 'draft', @xml, @settings, @by, now(), @by)
                """, new
            {
                id, ws = ws.Id, sid, key = input.Key, name = input.Name.Trim(), input.Description, input.Category, input.Icon,
                xml = BpmnWriter.Empty(input.Key, input.Name.Trim()), settings = new Jsonb(input.Settings ?? []), by = who.Id,
            }, ct));
            await audit.Write(who, "process.created", "process", id.ToString(), new { input.Key, input.Name }, ws.Id, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task Update(UserContext who, Guid id, ProcessInput input, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        await RequireWritable(p.WorkspaceId, ct);
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام فرایند لازم است."] });
        if (input.Settings is { } s)
        {
            if (s["due"] is JsonObject due)
            {
                // the case's deadline: a duration, an expression over the start form's fields or a decision table (Linter.CheckDue)
                var problems = new List<LintIssue>();
                Linter.CheckDue(due, "مهلت پرونده", null, expressions, problems);
                if (due["decisionKey"].S() is { Length: > 0 } table
                    && !await db.Scalar<bool>("select exists(select 1 from bpm.decisions where key = @table and workspace_id = @ws and deleted_at is null)",
                        new { table, ws = p.WorkspaceId }, ct))
                    problems.Add(LintIssue.Error("unknown_decision", $"جدول تصمیم مهلت پرونده «{table}» در فضای کاری این فرایند پیدا نشد."));
                if (problems.Where(x => x.IsError).Select(x => x.Message).ToArray() is { Length: > 0 } errors)
                    throw ApiException.Validation(new Dictionary<string, string[]> { ["settings.due"] = errors });
            }
            if (s["titleTemplate"].S() is { } tt && Connectors.Templates.HasPlaceholders(tt))
                foreach (Match m in Regex.Matches(tt, @"\{\{\s*(.+?)\s*\}\}"))
                    if (expressions.SyntaxError(m.Groups[1].Value) is { } err)
                        throw ApiException.Validation(new Dictionary<string, string[]> { ["settings.titleTemplate"] = ["قالب عنوان: " + err] });
        }
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, p.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.processes set name = @Name, description = @Description, category = @Category, icon = @Icon, settings = coalesce(@settings, settings), updated_at = now()
                where id = @id
                """, new { id, Name = input.Name.Trim(), input.Description, input.Category, input.Icon, settings = new Jsonb(input.Settings) }, ct));
            await securables.Rename(tx, p.SecurableId, input.Name.Trim(), ct);
            await audit.Write(who, "process.updated", "process", id.ToString(), new { input.Name, input.Category }, p.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task Archive(UserContext who, Guid id, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        await RequireWritable(p.WorkspaceId, ct);
        if (await db.Scalar<bool>("select exists(select 1 from bpm.instances where process_id = @id and status in ('active', 'suspended'))", new { id }, ct))
            throw ApiException.Conflict("این فرایند پرونده‌های در جریان دارد؛ ابتدا آن‌ها را ببندید.", "in_use");
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, p.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("update bpm.processes set status = 'archived', deleted_at = now(), key = key || '~' || substr(md5(random()::text), 1, 6) where id = @id", new { id }, ct));
            await ProcessEngine.CancelJobs(tx, $"bpm:tstart:{id}:%", ct);
            await audit.Write(who, "process.archived", "process", id.ToString(), new { p.Key, p.Name }, p.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task<Linter.LintResult> SaveDraft(UserContext who, Guid id, string xml, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        await RequireWritable(p.WorkspaceId, ct);
        var lint = await Linter.Run(xml, expressions, ReferencesIn(p.WorkspaceId), ct);
        if (lint.Model is null && lint.Issues.Any(i => i.Code is "xml" or "not_bpmn" or "empty"))
            throw new ApiException(422, "bpmn_invalid", lint.Issues[0].Message);
        RefuseInlineSecrets(lint);
        if (lint.Model is { } model) await connections.DemandUse(who, p, BpmnParser.Parse(p.DraftXml).Model, model, "save", ct);
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, p.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("update bpm.processes set draft_xml = @xml, draft_updated_at = now(), draft_updated_by = @by, updated_at = now() where id = @id",
                new { id, xml, by = who.Id }, ct));
        }, ct);
        return lint;
    }

    /// <summary>A model with a credential typed into it is not stored (draft or version): credentials live in connections.</summary>
    private static void RefuseInlineSecrets(Linter.LintResult lint)
    {
        var found = lint.Issues.Where(i => i.Code == "inline_secret").ToList();
        if (found.Count > 0) throw new ApiException(422, "inline_secret", found[0].Message) { Extra = new { issues = found } };
    }

    public async Task<Linter.LintResult> Lint(UserContext who, Guid id, string? xml, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        var lint = await Linter.Run(xml ?? p.DraftXml, expressions, ReferencesIn(p.WorkspaceId), ct);
        // what a publish would do to the decision tables its cases decide with (DecisionPins.Notes), said before it
        if (lint.Model is { } model && DecisionPins.Keys(model).Count > 0)
        {
            await using var c = await db.OpenAsync(ct);
            lint.Issues.AddRange(DecisionPins.Notes(model, await DecisionPins.Tables(c, p.WorkspaceId, model, ct),
                await DecisionPins.Of(c, null, p.Id, p.CurrentVersion, ct)));
        }
        return lint;
    }

    public sealed record PublishResult(int Version, IReadOnlyList<LintIssue> Warnings);

    public async Task<PublishResult> Publish(UserContext who, Guid id, PublishInput input, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        await RequireWritable(p.WorkspaceId, ct);
        var xml = input.Xml ?? p.DraftXml;
        var lint = await Linter.Run(xml, expressions, ReferencesIn(p.WorkspaceId), ct);
        RefuseInlineSecrets(lint);
        if (!lint.CanPublish)
            throw new ApiException(422, "lint", "فرایند خطا دارد و منتشر نمی‌شود.") { Extra = new { issues = lint.Issues } };
        var model = lint.Model!;
        // the publisher puts every call of the version into service: each connection it calls through must be theirs to use
        await connections.DemandUse(who, p, null, model, "publish", ct);
        var version = 0;
        List<LintIssue> notes = [];
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, p.WorkspaceId, ct);
            await c.ExecuteAsync(tx.Cmd("select 1 from bpm.processes where id = @id for update", new { id }, ct));
            var before = await DecisionPins.Of(c, tx, id, await c.ExecuteScalarAsync<int?>(tx.Cmd("select current_version from bpm.processes where id = @id", new { id }, ct)), ct);
            version = await c.ExecuteScalarAsync<int>(tx.Cmd("select coalesce(max(version), 0) + 1 from bpm.process_versions where process_id = @id", new { id }, ct));
            var versionId = Guid.CreateVersion7();
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.process_versions (id, process_id, version, bpmn_xml, model, published_by, note) values (@versionId, @id, @version, @xml, @model, @by, @note)
                """, new { versionId, id, version, xml, model = new Jsonb(model.ToJson()), by = who.Id, note = input.Note }, ct));
            // the decision tables of the version, each at its version now: what the version's cases decide with
            var pins = await DecisionPins.Write(c, tx, versionId, p.WorkspaceId, model, ct);
            // the tables taken at another version than the current version decides with, and drafts left out: never silent
            notes = DecisionPins.Notes(model, pins, before);
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.processes set status = 'published', current_version = @version, draft_xml = @xml, updated_at = now() where id = @id
                """, new { id, version, xml }, ct));
            p.CurrentVersion = version;
            p.Status = "published";
            await engine.ScheduleTimerStarts(tx, p, versionId, model, ct);
            await audit.Write(who, "process.published", "process", id.ToString(), new
            {
                version, note = input.Note, warnings = lint.Issues.Count, connections = Connectors.ConnectionStore.ConnectionNames(model),
                decisions = pins.Select(x => new { key = x.Key, id = x.DecisionId, version = x.Version }),
            }, p.WorkspaceId, tx, ct);
        }, ct);
        return new PublishResult(version, [.. lint.Issues, .. notes]);
    }

    // ------------------------------------------------------------------------------------------ decision tables
    public async Task<(Guid Id, Guid WorkspaceSecurable)> DecisionWorkspace(Guid? workspaceId, CancellationToken ct)
    {
        var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @workspaceId", new { workspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.BadRequest("فضای کاری پیدا نشد.");
        return (ws.Id, ws.SecurableId);
    }

    public List<string> ValidateDecision(JsonNode definition)
    {
        DecisionDefinition def;
        try { def = DecisionDefinition.From(definition); }
        catch (System.Text.Json.JsonException) { return ["ساختار جدول تصمیم درست نیست."]; }
        return DecisionEngine.Validate(def, expressions);
    }

    public async Task<Guid> CreateDecision(UserContext who, DecisionInput input, CancellationToken ct)
    {
        var (wsId, wsSecurable) = await DecisionWorkspace(input.WorkspaceId, ct);
        await access.Demand(who, wsSecurable, Perm.DesignProcess, ct, "برای ساخت جدول تصمیم دسترسی طراحی فرایند لازم است.");
        await RequireWritable(wsId, ct);
        if (string.IsNullOrWhiteSpace(input.Key) || !KeyPattern().IsMatch(input.Key))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["key"] = ["کلید باید با حرف کوچک لاتین شروع شود و فقط حرف، عدد، - و _ داشته باشد."] });
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام لازم است."] });
        if (ValidateDecision(input.Definition) is { Count: > 0 } errs) throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errs] });
        // keys are the workspace's own: the same key in another workspace is another table
        if (await db.Scalar<bool>("select exists(select 1 from bpm.decisions where workspace_id = @wsId and key = @Key and deleted_at is null)", new { wsId, input.Key }, ct))
            throw ApiException.Conflict("جدول تصمیمی با این کلید در این فضای کاری وجود دارد.", "duplicate");
        var id = Guid.CreateVersion7();
        var def = DecisionDefinition.From(input.Definition).ToJson();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, wsId, ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.decisions (id, workspace_id, key, name, description, version, definition, created_by, updated_at) values (@id, @wsId, @Key, @Name, @Description, 1, @def, @by, now())
                """, new { id, wsId, input.Key, Name = input.Name.Trim(), input.Description, def = new Jsonb(def), by = who.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.decision_versions (decision_id, version, definition, saved_by, note) values (@id, 1, @def, @by, @note)",
                new { id, def = new Jsonb(def), by = who.Id, note = input.Note }, ct));
            await audit.Write(who, "decision.created", "decision", id.ToString(), new { input.Key, input.Name }, wsId, tx, ct);
        }, ct);
        return id;
    }

    /// <summary>A table a designer of its workspace changes, its workspace not archived: (its workspace_id, that workspace's id).</summary>
    private async Task<(Guid? WorkspaceId, Guid WsId)> DecisionToDesign(UserContext who, Guid id, CancellationToken ct)
    {
        var row = await db.One<(Guid Id, Guid? WorkspaceId)>("select id, workspace_id from bpm.decisions where id = @id and deleted_at is null", new { id }, ct);
        if (row.Id == Guid.Empty) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
        var (wsId, wsSecurable) = await DecisionWorkspace(row.WorkspaceId, ct);
        await access.Demand(who, wsSecurable, Perm.DesignProcess, ct);
        await RequireWritable(wsId, ct);
        return (row.WorkspaceId, wsId);
    }

    /// <summary>What a save did: the table's (published) version, and whether the save left a draft.</summary>
    public sealed record DecisionSaved(int Version, bool Draft);

    /// <summary>
    /// Saves an edit of a table as its draft (name and description apply at once): the table's version — the one process
    /// versions are pinned to when they are published (<see cref="DecisionPins"/>) — stays as it is until
    /// <see cref="PublishDecision"/> makes the draft its next version, so an edit reaches no process, running or published
    /// later, until the table is published. Rules equal to the published version leave no draft.
    /// </summary>
    public async Task<DecisionSaved> UpdateDecision(UserContext who, Guid id, DecisionInput input, CancellationToken ct)
    {
        var (workspaceId, wsId) = await DecisionToDesign(who, id, ct);
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام لازم است."] });
        if (ValidateDecision(input.Definition) is { Count: > 0 } errs) throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errs] });
        var def = DecisionDefinition.From(input.Definition).ToJson();
        DecisionSaved saved = null!;
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, wsId, ct);
            var rows = (await c.QueryAsync<(int Version, bool Draft)>(tx.Cmd("""
                update bpm.decisions set name = @Name, description = @Description, updated_at = now(),
                  draft = case when definition = @def then null else @def end,
                  draft_saved_by = case when definition = @def then null else @by end,
                  draft_saved_at = case when definition = @def then null else now() end,
                  draft_note = case when definition = @def then null else @note end
                where id = @id and deleted_at is null returning version, draft is not null
                """, new { id, Name = input.Name.Trim(), input.Description, def = new Jsonb(def), by = who.Id, note = Note(input.Note) }, ct))).ToList();
            if (rows.Count == 0) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            saved = new DecisionSaved(rows[0].Version, rows[0].Draft);
            await audit.Write(who, "decision.updated", "decision", id.ToString(), new { version = saved.Version, draft = saved.Draft, input.Note }, workspaceId, tx, ct);
        }, ct);
        return saved;
    }

    /// <summary>
    /// Publishes a table's draft: it becomes the table's next version, immutable in bpm.decision_versions (who drafted it,
    /// who published it, the note — this one, or the draft's), which process versions are pinned to from their next
    /// publish on; that publish names the change (<see cref="DecisionPins.Notes"/>). 409 <c>no_draft</c> without a draft.
    /// The approval a publish waits for once deployments are governed is not built yet: a designer of the workspace
    /// publishes.
    /// </summary>
    public async Task<int> PublishDecision(UserContext who, Guid id, DecisionPublishInput input, CancellationToken ct)
    {
        var (workspaceId, wsId) = await DecisionToDesign(who, id, ct);
        var version = 0;
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, wsId, ct);
            // locked: a process version being published with the table takes it before or after, never half
            var d = (await c.QueryAsync<(int Version, string? Draft, Guid? DraftedBy, string? DraftNote)>(tx.Cmd(
                "select version, draft::text, draft_saved_by, draft_note from bpm.decisions where id = @id and deleted_at is null for update", new { id }, ct))).ToList();
            if (d.Count == 0) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            if (d[0].Draft is not { } draft) throw ApiException.Conflict("این جدول پیش‌نویس منتشرنشده‌ای ندارد.", "no_draft");
            if (ValidateDecision(JsonNode.Parse(draft)!) is { Count: > 0 } errs)
                throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errs] });
            version = d[0].Version + 1;
            var note = Note(input.Note) ?? d[0].DraftNote;
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.decisions set definition = draft, version = @version, draft = null, draft_saved_by = null, draft_saved_at = null, draft_note = null,
                  updated_at = now()
                where id = @id
                """, new { id, version }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.decision_versions (decision_id, version, definition, saved_by, note, drafted_by)
                select id, version, definition, @by, @note, @draftedBy from bpm.decisions where id = @id
                """, new { id, by = who.Id, note, draftedBy = d[0].DraftedBy }, ct));
            await audit.Write(who, "decision.published", "decision", id.ToString(), new { version, note, draftedBy = d[0].DraftedBy }, workspaceId, tx, ct);
        }, ct);
        return version;
    }

    /// <summary>Drops a table's draft (nothing to drop is no error); the published version stays as it is.</summary>
    public async Task DiscardDecisionDraft(UserContext who, Guid id, CancellationToken ct)
    {
        var (workspaceId, wsId) = await DecisionToDesign(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, wsId, ct);
            var dropped = await c.ExecuteAsync(tx.Cmd("""
                update bpm.decisions set draft = null, draft_saved_by = null, draft_saved_at = null, draft_note = null
                where id = @id and deleted_at is null and draft is not null
                """, new { id }, ct));
            if (dropped > 0) await audit.Write(who, "decision.draft_discarded", "decision", id.ToString(), null, workspaceId, tx, ct);
        }, ct);
    }

    private static string? Note(string? note) => string.IsNullOrWhiteSpace(note) ? null : note.Trim();

    public sealed record DecisionDeleted(int KeptFor);

    /// <summary>
    /// Deletes a table. Refused while the current version of a process decides with it (publish a version without it
    /// first). Otherwise the table leaves the lists, the pickers and new models (its key is free again) but stays,
    /// soft-deleted, with its versions for the older process versions that decide with them: their running cases go on
    /// deciding as they did. <see cref="DecisionDeleted.KeptFor"/> counts those process versions.
    /// </summary>
    public async Task<DecisionDeleted> DeleteDecision(UserContext who, Guid id, CancellationToken ct)
    {
        var row = await db.One<(Guid Id, Guid? WorkspaceId, string Key)>("select id, workspace_id, key from bpm.decisions where id = @id and deleted_at is null", new { id }, ct);
        if (row.Id == Guid.Empty) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
        var (wsId, wsSecurable) = await DecisionWorkspace(row.WorkspaceId, ct);
        await access.Demand(who, wsSecurable, Perm.DesignProcess, ct);
        await RequireWritable(wsId, ct);
        var kept = 0;
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, wsId, ct);
            // locked first: a version being published with the table finishes (and is counted) before the check
            if (await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select id from bpm.decisions where id = @id and deleted_at is null for update", new { id }, ct)) is null)
                throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
            var live = (await c.QueryAsync<(string Name, Guid SecurableId)>(tx.Cmd("""
                select distinct p.name, p.securable_id from bpm.process_decisions pd
                join bpm.process_versions v on v.id = pd.version_id
                join bpm.processes p on p.id = v.process_id and p.current_version = v.version
                where pd.decision_id = @id and p.deleted_at is null order by p.name
                """, new { id }, ct))).ToList();
            if (live.Count > 0)
            {
                // named as the table's «usedBy» names them (trimmed like the process list); the others only counted
                var named = new List<string>();
                foreach (var l in live)
                {
                    var pp = await access.Effective(who, l.SecurableId, ct);
                    if (pp.Has(Perm.BrowseStructure) || pp.Has(Perm.DesignProcess)) named.Add(l.Name);
                }
                var hidden = PersianText.ToPersianDigits((live.Count - named.Count).ToString(CultureInfo.InvariantCulture));
                var which = named.Count == 0 ? $"{hidden} فرایند که به آن دسترسی ندارید"
                    : named.Count == live.Count ? $"فرایند «{string.Join("، ", named)}»"
                    : $"فرایند «{string.Join("، ", named)}» و {hidden} فرایند دیگر که به آن دسترسی ندارید";
                throw ApiException.Conflict($"نسخهٔ جاری {which} با این جدول تصمیم می‌گیرد؛ نخست نسخه‌ای بی این جدول منتشر کنید.", "in_use");
            }
            kept = await c.ExecuteScalarAsync<int>(tx.Cmd("select count(distinct version_id)::int from bpm.process_decisions where decision_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update bpm.decisions set deleted_at = now(), updated_at = now() where id = @id", new { id }, ct));
            await audit.Write(who, "decision.deleted", "decision", id.ToString(), new { key = row.Key, keptFor = kept }, row.WorkspaceId, tx, ct);
        }, ct);
        return new DecisionDeleted(kept);
    }
}
