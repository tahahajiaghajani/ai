using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Forms.Services;

public sealed class FormRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Icon { get; set; }
    public string Kind { get; set; } = "form";
    public string Status { get; set; } = "draft";
    public int? CurrentVersion { get; set; }
    public JsonObject DraftSchema { get; set; } = new();
    public JsonObject Settings { get; set; } = new();
    public int DraftRev { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? WorkspaceName { get; set; }
    /// <summary>When the form's workspace was archived (frozen, <see cref="FormStore.RequireWritable"/>), as the form was read.</summary>
    public DateTime? WorkspaceArchivedAt { get; set; }

    /// <summary>Settings that apply now: those of the current published version.</summary>
    public FormSettingsDef LiveSettings => ParsedSchema.ParseSettings(Settings);
}

public sealed record FormInput(Guid WorkspaceId, string Key, string Title, string? Description, string? Icon, string? Kind, JsonObject? Schema);
public sealed record FormUpdate(string? Key, string? Title, string? Description, string? Icon, string? Kind, JsonObject? Schema, int? Rev);
public sealed record PublishInput(string? Note);

/// <summary>Forms and lists: definitions, the designer's draft, publishing (immutable versions) and schema lookups.</summary>
public sealed partial class FormStore(Db db, AccessService access, Securables securables, AuditService audit, JobQueue queue, SchemaCache cache,
    RecordSecurity security, IEnumerable<IFormInquiries> inquiries, IServiceProvider services)
{
    public const string Columns = """
        f.id, f.workspace_id, f.securable_id, f.key, f.title, f.description, f.icon, f.kind, f.status, f.current_version,
        f.draft_schema, f.settings, f.draft_rev, f.created_by, f.created_at, f.updated_at, f.deleted_at, w.name as workspace_name,
        w.archived_at as workspace_archived_at
        """;

    [GeneratedRegex("^[a-z][a-z0-9_-]{1,60}$")] private static partial Regex FormKeyRe();

    public async Task<FormRow?> Get(Guid id, CancellationToken ct = default, NpgsqlTransaction? tx = null)
    {
        var sql = $"select {Columns} from forms.forms f join core.workspaces w on w.id = f.workspace_id where f.id = @id and f.deleted_at is null";
        if (tx is not null) return await tx.Connection!.QueryFirstOrDefaultAsync<FormRow>(tx.Cmd(sql, new { id }, ct));
        return await db.One<FormRow>(sql, new { id }, ct);
    }

    public Task<FormRow?> GetByKey(string key, CancellationToken ct = default) =>
        db.One<FormRow>($"select {Columns} from forms.forms f join core.workspaces w on w.id = f.workspace_id where f.key = @key and f.deleted_at is null", new { key }, ct);

    /// <summary>The forms with any of these ids, and every form with any of these keys: what the rules of data that went
    /// through them are read from (<see cref="RecordStore.ReadThrough"/>). Deleted forms too: data a form captured keeps
    /// its sensitive and hidden fields after the form is deleted (a process may still hold it, and a form's key may be
    /// given to a new form afterwards).</summary>
    public async Task<List<FormRow>> RulesOf(IReadOnlyCollection<Guid> ids, IReadOnlyCollection<string> keys, CancellationToken ct = default) =>
        ids.Count == 0 && keys.Count == 0 ? [] : (await db.Query<FormRow>($"""
            select {Columns} from forms.forms f join core.workspaces w on w.id = f.workspace_id
            where f.id = any(@ids) or f.key = any(@keys)
            """, new { ids = ids.ToArray(), keys = keys.ToArray() }, ct)).ToList();

    public async Task<FormRow> Require(Guid id, CancellationToken ct = default) => await Get(id, ct) ?? throw ApiException.NotFound("فرم پیدا نشد.");

    /// <summary>
    /// Refuses a write into a form of an archived workspace (409 <see cref="WorkspaceGuard.Code"/>): records, comments,
    /// links, imports and design. Inside the writing transaction (<paramref name="tx"/>) the workspace row is read
    /// key-share locked until it ends (<see cref="WorkspaceGuard"/>): an archive waits for the write, a write after it is
    /// refused. Without one it answers as the form was read (an early refusal before heavy work: the write's transaction
    /// asks again).
    /// </summary>
    public async Task RequireWritable(FormRow form, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        if (tx is not null) await WorkspaceGuard.RequireWritable(tx, form.WorkspaceId, ct);
        else if (form.WorkspaceArchivedAt is not null) throw WorkspaceGuard.Refusal(form.WorkspaceName);
    }

    /// <summary>A published version's schema (cached; versions never change).</summary>
    public async Task<(JsonObject Raw, ParsedSchema Parsed)?> Version(Guid formId, int version, CancellationToken ct = default, NpgsqlTransaction? tx = null)
    {
        if (cache.TryGet(formId, version, out var hit)) return hit;
        const string sql = "select schema from forms.form_versions where form_id = @formId and version = @version";
        var raw = tx is not null
            ? await tx.Connection!.QueryFirstOrDefaultAsync<JsonObject>(tx.Cmd(sql, new { formId, version }, ct))
            : await db.One<JsonObject>(sql, new { formId, version }, ct);
        if (raw is null) return null;
        // a version published before the server cleaned static HTML is served cleaned (the stored version stays as it was)
        StaticHtml.CleanSchema(raw);
        var entry = SchemaCache.Entry(raw);
        // read inside a transaction it may be the version that transaction publishes: kept once committed
        db.AfterCommit(() => cache.Store(formId, version, entry));
        return entry;
    }

    /// <summary>The current published schema, or the draft when the form was never published.</summary>
    public async Task<(JsonObject Raw, ParsedSchema Parsed, int? Version)> Current(FormRow form, CancellationToken ct = default)
    {
        if (form.CurrentVersion is { } v && await Version(form.Id, v, ct) is { } hit) return (hit.Raw, hit.Parsed, v);
        return (form.DraftSchema, ParsedSchema.Parse(form.DraftSchema), null);
    }

    public async Task<ParsedSchema?> PublishedByKey(string key, CancellationToken ct = default)
    {
        var f = await GetByKey(key, ct);
        if (f?.CurrentVersion is not { } v) return null;
        return (await Version(f.Id, v, ct))?.Parsed;
    }

    public Task<Perm> Perms(UserContext who, FormRow form, CancellationToken ct = default) => access.Effective(who, form.SecurableId, ct);

    // ------------------------------------------------------------------ lint

    /// <summary>Lints a schema, resolving the source forms of lookups and the forms named checks count (published versions,
    /// with the fields sensitive in any of their versions) and whether the connections of inquiries exist.
    /// <paramref name="self"/>: the form the schema is a draft of (a check that counts it reads the draft and the fields
    /// sensitive in its published versions).</summary>
    public async Task<List<LintIssue>> Lint(JsonNode? schema, CancellationToken ct = default, FormRow? self = null)
    {
        var sources = new Dictionary<string, ParsedSchema?>(StringComparer.Ordinal);
        var ever = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        var connections = new Dictionary<string, bool>(StringComparer.Ordinal);
        IReadOnlySet<string> selfEver = new HashSet<string>();
        if (schema is JsonObject o)
        {
            foreach (var key in SourceKeys(o))
                if (!sources.ContainsKey(key)) sources[key] = await PublishedByKey(key, ct);
            var settings = o["settings"] as JsonObject;
            foreach (var check in (settings?["checks"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (J.Str(check, "form")?.Trim() is not { Length: > 0 } key || key == self?.Key || ever.ContainsKey(key)) continue;
                var target = await GetByKey(key, ct);
                if (target?.CurrentVersion is not { } v || await Version(target.Id, v, ct) is not { } published) { sources[key] = null; continue; }
                sources[key] = published.Parsed;
                ever[key] = await security.SensitiveInAnyVersion(target, published.Parsed, ct);
            }
            if (self?.CurrentVersion is { } sv && await Version(self.Id, sv, ct) is { } own)
                selfEver = await security.SensitiveInAnyVersion(self, own.Parsed, ct);
            var service = inquiries.FirstOrDefault();
            foreach (var inquiry in (settings?["inquiries"] as JsonArray ?? []).OfType<JsonObject>())
                if (J.Str(inquiry, "connection")?.Trim() is { Length: > 0 } name && !connections.ContainsKey(name))
                    connections[name] = service is not null && await service.Exists(name, ct);
        }
        return FormLinter.Lint(schema, new LintEnv
        {
            SourceForm = k => sources.GetValueOrDefault(k),
            SensitiveEver = k => k is null ? selfEver : ever.GetValueOrDefault(k) ?? new HashSet<string>(),
            ConnectionExists = name => connections.GetValueOrDefault(name),
            SelfKey = self?.Key,
        });
    }

    /// <summary>
    /// What publishing named checks and inquiries asks of the person, for those new or changed since the published version:
    /// to read every record a check counts — of another form or of this one — without a row filter, «own records only» or a
    /// record with unique permissions they may not read (<see cref="RecordSecurity.ReadsEvery"/>: its answer tells whoever
    /// saves about all of them, so its designer answers for all of them), and the right a process model needs on each
    /// connection an inquiry calls («طراحی فرایند»; a refusal is audited).
    /// </summary>
    private async Task DemandRuleRights(UserContext who, FormRow form, ParsedSchema next, ParsedSchema? previous, CancellationToken ct)
    {
        if (who.IsSystem) return;
        static JsonObject? Entry(ParsedSchema? s, string list, string key) =>
            (s?.Raw["settings"]?[list] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(x => J.Str(x, "key")?.Trim() == key);
        bool Changed(string list, string key) => Entry(previous, list, key) is not { } before || !JsonNode.DeepEquals(before, Entry(next, list, key));

        foreach (var check in next.Settings.Checks.Where(c => Changed("checks", c.Key)))
        {
            var target = check.Form is null || check.Form == form.Key ? form : await GetByKey(check.Form, ct);
            if (target is null) continue; // the linter refused it
            if (await security.ReadsEvery(who, target, ct)) continue;
            throw AccessService.Refusal(target.SecurableId,
                $"بررسی «{check.Label}» همهٔ رکوردهای فرم «{target.Title}» را می‌شمارد؛ برای انتشار آن باید همهٔ موارد آن فرم را بی‌محدودیت ببینید.");
        }
        var service = inquiries.FirstOrDefault();
        foreach (var name in next.Settings.Inquiries.Where(q => Changed("inquiries", q.Key)).Select(q => q.Connection).Distinct(StringComparer.Ordinal))
        {
            var refusal = service is null ? new InquiryRefusal("استعلام بیرونی در این نصب در دسترس نیست.", null) : await service.Refusal(who, name, ct);
            if (refusal is null) continue;
            await audit.Write(who, "form.connection_refused", "form", form.Id.ToString(), new { key = form.Key, connection = name }, form.WorkspaceId, ct: ct);
            throw refusal.SecurableId is { } sid ? AccessService.Refusal(sid, refusal.Message) : ApiException.Forbidden(refusal.Message);
        }
    }

    private static IEnumerable<string> SourceKeys(JsonNode? n)
    {
        switch (n)
        {
            case JsonObject o:
                if (o["optionsSource"] is JsonObject src && J.Str(src, "formKey") is { Length: > 0 } k) yield return k;
                foreach (var (_, v) in o) foreach (var x in SourceKeys(v)) yield return x;
                break;
            case JsonArray a:
                foreach (var v in a) foreach (var x in SourceKeys(v)) yield return x;
                break;
        }
    }

    // ------------------------------------------------------------------ create / update

    public async Task<Guid> Create(UserContext who, FormInput input, CancellationToken ct = default)
    {
        var ws = await db.One<(Guid Id, Guid SecurableId, string Name, bool Archived)>(
            "select id, securable_id, name, archived_at is not null from core.workspaces where id = @id", new { id = input.WorkspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.ManageLists, ct, "برای ساخت فرم در این فضای کاری دسترسی طراحی لازم است.");
        if (ws.Archived) throw WorkspaceGuard.Refusal(ws.Name);
        var key = (input.Key ?? "").Trim().ToLowerInvariant();
        var errors = new Dictionary<string, string[]>();
        if (!FormKeyRe().IsMatch(key)) errors["key"] = ["کلید باید با حرف لاتین کوچک شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
        if (string.IsNullOrWhiteSpace(input.Title)) errors["title"] = ["عنوان لازم است."];
        if (input.Kind is not (null or "form" or "list")) errors["kind"] = ["نوع باید فرم یا فهرست باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (await db.Scalar<bool>("select exists(select 1 from forms.forms where key = @key and deleted_at is null)", new { key }, ct))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["key"] = ["فرمی با این کلید وجود دارد."] });
        var schema = input.Schema ?? new JsonObject { ["components"] = new JsonArray() };
        if (schema["components"] is not JsonArray) schema["components"] = new JsonArray();
        StaticHtml.CleanSchema(schema);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, ws.Id, ct);
            var sid = await securables.Create(tx, "form", ws.SecurableId, input.Title.Trim(), who.Id, ws.Id, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.forms (id, workspace_id, securable_id, key, title, description, icon, kind, draft_schema, created_by)
                values (@id, @ws, @sid, @key, @title, @Description, @Icon, @kind, @schema, @by)
                """, new { id, ws = ws.Id, sid, key, title = input.Title.Trim(), input.Description, input.Icon, kind = input.Kind ?? "form", schema = new Jsonb(schema), by = who.Id }, ct));
            await audit.Write(who, "form.created", "form", id.ToString(), new { key, title = input.Title, kind = input.Kind ?? "form" }, ws.Id, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    /// <summary>Saves meta data and the designer's draft (optimistic concurrency on the draft revision).</summary>
    public async Task<int> Update(UserContext who, Guid id, FormUpdate input, CancellationToken ct = default)
    {
        var form = await Require(id, ct);
        await access.Demand(who, form.SecurableId, Perm.ManageLists, ct, "برای طراحی این فرم دسترسی لازم است.");
        await RequireWritable(form);
        var errors = new Dictionary<string, string[]>();
        string? newKey = null;
        if (input.Key is { } k && k.Trim().ToLowerInvariant() != form.Key)
        {
            newKey = k.Trim().ToLowerInvariant();
            if (form.CurrentVersion is not null) errors["key"] = ["کلید فرم منتشرشده تغییر نمی‌کند (فرایندها با آن به فرم وصل‌اند)."];
            else if (!FormKeyRe().IsMatch(newKey)) errors["key"] = ["کلید باید با حرف لاتین کوچک شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
            else if (await db.Scalar<bool>("select exists(select 1 from forms.forms where key = @newKey and id <> @id and deleted_at is null)", new { newKey, id }, ct))
                errors["key"] = ["فرمی با این کلید وجود دارد."];
        }
        if (input.Title is not null && string.IsNullOrWhiteSpace(input.Title)) errors["title"] = ["عنوان لازم است."];
        if (input.Kind is not (null or "form" or "list")) errors["kind"] = ["نوع باید فرم یا فهرست باشد."];
        if (input.Schema is { } s && s["components"] is not JsonArray) errors["schema"] = ["طرح فرم فهرست اجزا (components) ندارد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        // static HTML is kept only as far as the allowlist goes, in the draft as in every version published from it
        if (input.Schema is { } draft) StaticHtml.CleanSchema(draft);

        int rev = 0;
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(form, tx, ct);
            var current = await c.ExecuteScalarAsync<int>(tx.Cmd("select draft_rev from forms.forms where id = @id for update", new { id }, ct));
            if (input.Schema is not null && input.Rev is { } r && r != current)
                throw ApiException.Conflict("طرح این فرم را شخص دیگری در این فاصله ذخیره کرده است؛ صفحه را دوباره بارگذاری کنید.", "draft_conflict");
            // Jsonb(null) sends a typed SQL null (a null ICustomQueryParameter member makes Dapper throw): details only keep the draft
            rev = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                update forms.forms set
                  key = coalesce(@newKey, key), title = coalesce(@title, title), description = coalesce(@Description, description),
                  icon = coalesce(@Icon, icon), kind = coalesce(@Kind, kind),
                  draft_schema = coalesce(@schema, draft_schema), draft_rev = draft_rev + case when @schema is null then 0 else 1 end,
                  updated_at = now()
                where id = @id returning draft_rev
                """, new { id, newKey, title = input.Title?.Trim(), input.Description, input.Icon, input.Kind, schema = new Jsonb(input.Schema) }, ct));
            if (input.Title is { } t && t.Trim() != form.Title) await securables.Rename(tx, form.SecurableId, t.Trim(), ct);
            await audit.Write(who, "form.updated", "form", id.ToString(),
                new { key = newKey ?? form.Key, title = input.Title, draft = input.Schema is not null, rev }, form.WorkspaceId, tx, ct);
        }, ct);
        // a published form's dataset is called by its title
        if (form.CurrentVersion is not null && input.Title is { } named && named.Trim() != form.Title) Changed(id);
        return rev;
    }

    public async Task<int> Publish(UserContext who, Guid id, string? note, CancellationToken ct = default)
    {
        var form = await Require(id, ct);
        await access.Demand(who, form.SecurableId, Perm.ManageLists, ct, "برای انتشار این فرم دسترسی طراحی لازم است.");
        await RequireWritable(form);
        var issues = await Lint(form.DraftSchema, ct, form);
        if (FormLinter.HasErrors(issues))
            throw new ApiException(422, "lint", "طرح فرم خطا دارد و منتشر نمی‌شود.")
            {
                Errors = issues.Where(i => i.Severity == "error").GroupBy(i => i.Key ?? "_form").ToDictionary(g => g.Key, g => g.Select(i => i.Message).ToArray()),
            };
        var schema = (JsonObject)form.DraftSchema.DeepClone();
        // a draft saved before the server cleaned static HTML is cleaned here: no published version carries more than the allowlist
        StaticHtml.CleanSchema(schema);
        var settings = schema["settings"] as JsonObject ?? new JsonObject();
        var parsed = ParsedSchema.Parse((JsonObject)schema.DeepClone());
        // fields newly made sensitive or hidden: titles and search text of older records still hold their values
        var previous = form.CurrentVersion is { } pv ? (await Version(id, pv, ct))?.Parsed : null;
        await DemandRuleRights(who, form, parsed, previous, ct);
        var restricts = previous is not null && RetitleJob.Restricted(parsed).Except(RetitleJob.Restricted(previous)).Any();
        // the workflow: the names its conditions use resolve, and its actions are rules the publisher may make — kept as
        // rules of the form by the automation module (IWorkflowActions), in the publishing transaction below
        var workflowActions = services.GetServices<IWorkflowActions>().ToList();
        var flow = await RecordWorkflow.PublishErrors(db, access, who, parsed, ct);
        foreach (var hook in workflowActions)
            foreach (var (_, messages) in await hook.Check(who, id, schema, ct)) flow.AddRange(messages);
        if (flow.Count > 0)
            throw new ApiException(422, "lint", "طرح فرم خطا دارد و منتشر نمی‌شود.") { Errors = new Dictionary<string, string[]> { [WorkflowLinter.Key] = [.. flow.Distinct()] } };
        var version = 0;
        var realigned = 0;
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(form, tx, ct);
            version = await c.ExecuteScalarAsync<int>(tx.Cmd("select coalesce(max(version), 0) + 1 from forms.form_versions where form_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.form_versions (form_id, version, schema, published_by, note) values (@id, @version, @schema, @by, @note)
                """, new { id, version, schema = new Jsonb(schema), by = who.Id, note }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                update forms.forms set status = 'published', current_version = @version, settings = @settings, updated_at = now() where id = @id
                """, new { id, version, settings = new Jsonb(settings) }, ct));
            foreach (var hook in workflowActions) await hook.Sync(tx, who, id, schema, ct);
            // $resolvedAt of the records follows the statuses and categories this version gives them
            realigned = await RecordWorkflow.Realign(tx, id, previous?.Workflow, parsed.Workflow, ct);
            var hadIndexes = await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from forms.field_indexes where form_id = @id)", new { id }, ct));
            if (hadIndexes || parsed.Fields.Any(f => f.Indexed))
                await queue.Enqueue(Lanes.System, IndexJob.KindName, new { formId = id }, new EnqueueOptions(DedupeKey: $"forms.index:{id}", MaxAttempts: 3), tx, ct);
            if (restricts)
                await queue.Enqueue(Lanes.System, RetitleJob.KindName, new { formId = id }, new EnqueueOptions(DedupeKey: $"forms.retitle:{id}:{version}", MaxAttempts: 3), tx, ct);
            await audit.Write(who, "form.published", "form", id.ToString(), new { key = form.Key, version, note, resolvedAtRealigned = realigned },
                form.WorkspaceId, tx, ct);
        }, ct);
        Changed(id);
        return version;
    }

    /// <summary>Tells what keeps the published forms it read (<see cref="IFormChanges"/>: the report catalogue) that this one changed.</summary>
    private void Changed(Guid id)
    {
        foreach (var listener in services.GetServices<IFormChanges>()) listener.Changed(id);
    }

    /// <summary>Copies a published version into the draft (the designer then publishes it as a new version).</summary>
    public async Task<int> RestoreVersion(UserContext who, Guid id, int version, CancellationToken ct = default)
    {
        var form = await Require(id, ct);
        await access.Demand(who, form.SecurableId, Perm.ManageLists, ct);
        await RequireWritable(form);
        var v = await Version(id, version, ct) ?? throw ApiException.NotFound("نسخه پیدا نشد.");
        // the cached version is shared: the copy is cleaned (a version published before the server cleaned static HTML)
        var raw = (JsonObject)v.Raw.DeepClone();
        StaticHtml.CleanSchema(raw);
        var rev = 0;
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(form, tx, ct);
            rev = await c.ExecuteScalarAsync<int>(tx.Cmd("update forms.forms set draft_schema = @schema, draft_rev = draft_rev + 1, updated_at = now() where id = @id returning draft_rev",
                new { id, schema = new Jsonb(raw) }, ct));
            await audit.Write(who, "form.version_restored", "form", id.ToString(), new { version }, form.WorkspaceId, tx, ct);
        }, ct);
        return rev;
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct = default)
    {
        var form = await Require(id, ct);
        await access.Demand(who, form.SecurableId, Perm.ManageLists, ct);
        await RequireWritable(form);
        await db.Tx(async (c, tx) =>
        {
            await RequireWritable(form, tx, ct);
            await c.ExecuteAsync(tx.Cmd("update forms.forms set deleted_at = now(), status = 'archived', updated_at = now() where id = @id", new { id }, ct));
            await audit.Write(who, "form.deleted", "form", id.ToString(), new { key = form.Key, title = form.Title }, form.WorkspaceId, tx, ct);
        }, ct);
        Changed(id);
    }

    /// <summary>
    /// Takes away a form that work which then failed had just made (the composer's commit), outside the rights of whoever it was made for:
    /// the workspace may have been archived, or their right taken away, since. False when it was gone already. The caller audits it.
    /// </summary>
    internal async Task<bool> Withdraw(Guid id, CancellationToken ct = default)
    {
        var gone = await db.Exec("update forms.forms set deleted_at = now(), status = 'archived', updated_at = now() where id = @id and deleted_at is null", new { id }, ct) > 0;
        if (gone) Changed(id);
        return gone;
    }

    /// <summary>Forms the person may see (BrowseStructure), with their permission codes. Forms of archived workspaces are
    /// left out, unless their workspace is the one asked for (its page in the archive: read-only).</summary>
    public async Task<List<(FormRow Form, Perm Perms)>> Visible(UserContext who, Guid? workspaceId, string? q, string? kind, bool publishedOnly, CancellationToken ct = default)
    {
        var rows = await db.Query<FormRow>($"""
            select {Columns} from forms.forms f join core.workspaces w on w.id = f.workspace_id
            where f.deleted_at is null
              and (@workspaceId::uuid is null and w.archived_at is null or f.workspace_id = @workspaceId)
              and (@kind::text is null or f.kind = @kind)
              and (@published = false or f.current_version is not null)
              and (@q::text is null or core.fa_normalize(f.title || ' ' || f.key || ' ' || coalesce(f.description, '')) like '%' || core.fa_normalize(@q) || '%')
            order by f.title
            """, new { workspaceId, kind, published = publishedOnly, q = string.IsNullOrWhiteSpace(q) ? null : q.Trim() }, ct);
        var result = new List<(FormRow, Perm)>();
        // their securables and ACLs read at once, not one by one after a permission change
        await access.Warm(rows.Select(f => f.SecurableId), ct);
        foreach (var f in rows)
        {
            var p = await access.Effective(who, f.SecurableId, ct);
            if (p.Has(Perm.BrowseStructure)) result.Add((f, p));
        }
        return result;
    }

    public static object Summary(FormRow f, Perm p) => new
    {
        f.Id, f.Key, f.Title, f.Description, f.Icon, f.Kind, f.Status, f.CurrentVersion, f.WorkspaceId, f.WorkspaceName, f.SecurableId,
        f.CreatedAt, f.UpdatedAt, permissions = Raval.Core.Access.Perms.Codes(p),
        // read-only until the workspace is restored (RequireWritable)
        workspaceArchived = f.WorkspaceArchivedAt is not null,
        canSubmit = Submittable(f, p),
    };

    /// <summary>Whether the person adds records on the form's own page («ثبت»), as its fill page decides (by-key's canSubmit):
    /// AddItems on a published form of a workspace in use — but not on a case form, whose records come only through its process
    /// (itemLevel.edit «none»), unless they design it. AddItems alone (the «submit» level of a process's starters) is no
    /// «ثبت» there.</summary>
    public static bool Submittable(FormRow f, Perm p) =>
        f.CurrentVersion is not null && f.WorkspaceArchivedAt is null && p.Has(Perm.AddItems)
        && (f.LiveSettings.ItemEdit != "none" || p.Has(Perm.ManageLists));
}
