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
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Api;

public sealed record ProcessInput(Guid? WorkspaceId, string Key, string Name, string? Description, string? Category, string? Icon, JsonObject? Settings);
public sealed record DraftInput(string Xml);
public sealed record PublishInput(string? Xml, string? Note);
public sealed record DecisionInput(Guid? WorkspaceId, string Key, string Name, string? Description, JsonNode Definition, string? Note);

/// <summary>Forms, decision tables and processes as the linter sees them.</summary>
public sealed class DbReferenceChecker(Db db, IFormRecords? forms) : IReferenceChecker
{
    public bool FormsAvailable => forms is not null;

    public async Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct)
    {
        if (forms is null) return null;
        var def = await forms.GetFormByKey(key, version, ct);
        return def is null ? null : forms.Fields(def.Schema).Select(f => f.Key).ToHashSet();
    }

    public async Task<bool> DecisionExists(string key, CancellationToken ct) =>
        await db.Scalar<bool>("select exists(select 1 from bpm.decisions where key = @key)", new { key }, ct);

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
        if (!mine.Has(perm)) throw ApiException.Forbidden();
        return p;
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
        var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @id and archived_at is null", new { id = input.WorkspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.BadRequest("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.DesignProcess, ct, "برای ساخت فرایند در این فضای کاری دسترسی طراحی فرایند لازم است.");
        if (await db.Scalar<bool>("select exists(select 1 from bpm.processes where key = @Key and deleted_at is null)", input, ct))
            throw ApiException.Conflict("فرایندی با این کلید وجود دارد.", "duplicate");
        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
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
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام فرایند لازم است."] });
        if (input.Settings is { } s)
        {
            if (s["due"] is JsonObject due && due["duration"].S() is { } d && !Calendar.IsoDuration.TryParse(d, out _))
                throw ApiException.Validation(new Dictionary<string, string[]> { ["settings.due"] = ["مدت مهلت پرونده درست نیست (نمونه: P10D)."] });
            if (s["titleTemplate"].S() is { } tt && Connectors.Templates.HasPlaceholders(tt))
                foreach (Match m in Regex.Matches(tt, @"\{\{\s*(.+?)\s*\}\}"))
                    if (expressions.SyntaxError(m.Groups[1].Value) is { } err)
                        throw ApiException.Validation(new Dictionary<string, string[]> { ["settings.titleTemplate"] = ["قالب عنوان: " + err] });
        }
        await db.Tx(async (c, tx) =>
        {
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
        if (await db.Scalar<bool>("select exists(select 1 from bpm.instances where process_id = @id and status in ('active', 'suspended'))", new { id }, ct))
            throw ApiException.Conflict("این فرایند پرونده‌های در جریان دارد؛ ابتدا آن‌ها را ببندید.", "in_use");
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update bpm.processes set status = 'archived', deleted_at = now(), key = key || '~' || substr(md5(random()::text), 1, 6) where id = @id", new { id }, ct));
            await ProcessEngine.CancelJobs(tx, $"bpm:tstart:{id}:%", ct);
            await audit.Write(who, "process.archived", "process", id.ToString(), new { p.Key, p.Name }, p.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task<Linter.LintResult> SaveDraft(UserContext who, Guid id, string xml, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        var lint = await Linter.Run(xml, expressions, References, ct);
        if (lint.Model is null && lint.Issues.Any(i => i.Code is "xml" or "not_bpmn" or "empty"))
            throw new ApiException(422, "bpmn_invalid", lint.Issues[0].Message);
        RefuseInlineSecrets(lint);
        if (lint.Model is { } model) await connections.DemandUse(who, p, BpmnParser.Parse(p.DraftXml).Model, model, "save", ct);
        await db.Exec("update bpm.processes set draft_xml = @xml, draft_updated_at = now(), draft_updated_by = @by, updated_at = now() where id = @id",
            new { id, xml, by = who.Id }, ct);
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
        return await Linter.Run(xml ?? p.DraftXml, expressions, References, ct);
    }

    public sealed record PublishResult(int Version, IReadOnlyList<LintIssue> Warnings);

    public async Task<PublishResult> Publish(UserContext who, Guid id, PublishInput input, CancellationToken ct)
    {
        var p = await Visible(who, id, Perm.DesignProcess, ct);
        var xml = input.Xml ?? p.DraftXml;
        var lint = await Linter.Run(xml, expressions, References, ct);
        RefuseInlineSecrets(lint);
        if (!lint.CanPublish)
            throw new ApiException(422, "lint", "فرایند خطا دارد و منتشر نمی‌شود.") { Extra = new { issues = lint.Issues } };
        var model = lint.Model!;
        // the publisher puts every call of the version into service: each connection it calls through must be theirs to use
        await connections.DemandUse(who, p, null, model, "publish", ct);
        var version = 0;
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("select 1 from bpm.processes where id = @id for update", new { id }, ct));
            version = await c.ExecuteScalarAsync<int>(tx.Cmd("select coalesce(max(version), 0) + 1 from bpm.process_versions where process_id = @id", new { id }, ct));
            var versionId = Guid.CreateVersion7();
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.process_versions (id, process_id, version, bpmn_xml, model, published_by, note) values (@versionId, @id, @version, @xml, @model, @by, @note)
                """, new { versionId, id, version, xml, model = new Jsonb(model.ToJson()), by = who.Id, note = input.Note }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update bpm.processes set status = 'published', current_version = @version, draft_xml = @xml, updated_at = now() where id = @id
                """, new { id, version, xml }, ct));
            p.CurrentVersion = version;
            p.Status = "published";
            await engine.ScheduleTimerStarts(tx, p, versionId, model, ct);
            await audit.Write(who, "process.published", "process", id.ToString(),
                new { version, note = input.Note, warnings = lint.Issues.Count, connections = Connectors.ConnectionStore.ConnectionNames(model) }, p.WorkspaceId, tx, ct);
        }, ct);
        return new PublishResult(version, lint.Issues);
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
        if (string.IsNullOrWhiteSpace(input.Key) || !KeyPattern().IsMatch(input.Key))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["key"] = ["کلید باید با حرف کوچک لاتین شروع شود و فقط حرف، عدد، - و _ داشته باشد."] });
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام لازم است."] });
        if (ValidateDecision(input.Definition) is { Count: > 0 } errs) throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errs] });
        if (await db.Scalar<bool>("select exists(select 1 from bpm.decisions where key = @Key)", input, ct)) throw ApiException.Conflict("جدول تصمیمی با این کلید وجود دارد.", "duplicate");
        var id = Guid.CreateVersion7();
        var def = DecisionDefinition.From(input.Definition).ToJson();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.decisions (id, workspace_id, key, name, description, version, definition, created_by, updated_at) values (@id, @wsId, @Key, @Name, @Description, 1, @def, @by, now())
                """, new { id, wsId, input.Key, Name = input.Name.Trim(), input.Description, def = new Jsonb(def), by = who.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.decision_versions (decision_id, version, definition, saved_by, note) values (@id, 1, @def, @by, @note)",
                new { id, def = new Jsonb(def), by = who.Id, note = input.Note }, ct));
            await audit.Write(who, "decision.created", "decision", id.ToString(), new { input.Key, input.Name }, wsId, tx, ct);
        }, ct);
        return id;
    }

    public async Task<int> UpdateDecision(UserContext who, Guid id, DecisionInput input, CancellationToken ct)
    {
        var row = await db.One<(Guid Id, Guid? WorkspaceId)>("select id, workspace_id from bpm.decisions where id = @id", new { id }, ct);
        if (row.Id == Guid.Empty) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
        var (_, wsSecurable) = await DecisionWorkspace(row.WorkspaceId, ct);
        await access.Demand(who, wsSecurable, Perm.DesignProcess, ct);
        if (string.IsNullOrWhiteSpace(input.Name)) throw ApiException.Validation(new Dictionary<string, string[]> { ["name"] = ["نام لازم است."] });
        if (ValidateDecision(input.Definition) is { Count: > 0 } errs) throw ApiException.Validation(new Dictionary<string, string[]> { ["definition"] = [.. errs] });
        var def = DecisionDefinition.From(input.Definition).ToJson();
        var version = 0;
        await db.Tx(async (c, tx) =>
        {
            version = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                update bpm.decisions set name = @Name, description = @Description, definition = @def, version = version + 1, updated_at = now() where id = @id returning version
                """, new { id, Name = input.Name.Trim(), input.Description, def = new Jsonb(def) }, ct));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.decision_versions (decision_id, version, definition, saved_by, note) values (@id, @version, @def, @by, @note)",
                new { id, version, def = new Jsonb(def), by = who.Id, note = input.Note }, ct));
            await audit.Write(who, "decision.updated", "decision", id.ToString(), new { version, input.Note }, row.WorkspaceId, tx, ct);
        }, ct);
        return version;
    }

    public async Task DeleteDecision(UserContext who, Guid id, CancellationToken ct)
    {
        var row = await db.One<(Guid Id, Guid? WorkspaceId, string Key)>("select id, workspace_id, key from bpm.decisions where id = @id", new { id }, ct);
        if (row.Id == Guid.Empty) throw ApiException.NotFound("جدول تصمیم پیدا نشد.");
        var (_, wsSecurable) = await DecisionWorkspace(row.WorkspaceId, ct);
        await access.Demand(who, wsSecurable, Perm.DesignProcess, ct);
        var used = await db.Query<string>("""
            select p.name from bpm.processes p join bpm.process_versions v on v.process_id = p.id and v.version = p.current_version
            where p.deleted_at is null and jsonb_path_exists(v.model, '$.nodes.*.config ? (@.decisionKey == $k || @.connector.decisionKey == $k)', jsonb_build_object('k', @key::text))
            """, new { key = row.Key }, ct);
        if (used.Any()) throw ApiException.Conflict($"این جدول در فرایند «{string.Join("، ", used)}» به کار رفته است.", "in_use");
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("delete from bpm.decisions where id = @id", new { id }, ct));
            await audit.Write(who, "decision.deleted", "decision", id.ToString(), new { row.Key }, row.WorkspaceId, tx, ct);
        }, ct);
    }
}
