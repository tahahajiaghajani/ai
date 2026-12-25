using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

public sealed class RecordRow
{
    public Guid Id { get; set; }
    public Guid FormId { get; set; }
    public int FormVersion { get; set; }
    public string? Number { get; set; }
    public JsonObject Data { get; set; } = new();
    public string Status { get; set; } = "submitted";
    public Guid? SecurableId { get; set; }
    public Guid? OwnerId { get; set; }
    public Guid? OrgUnitId { get; set; }
    public Guid? ProcessInstanceId { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int Version { get; set; }
    public DateTime? DeletedAt { get; set; }
    public string? Title { get; set; }
    public DateTime? SubmittedAt { get; set; }
    /// <summary>When the workflow status last entered the «انجام‌شده» category ($resolvedAt).</summary>
    public DateTime? ResolvedAt { get; set; }
    public string? CreatedByName { get; set; }
    public string? UpdatedByName { get; set; }
    public string? OwnerName { get; set; }
    public bool UniquePermissions { get; set; }
}

/// <summary>A record as the API saves it. <paramref name="FormVersion"/>: the form version the page edited it on (an edit on
/// the current version moves a record of an older one: RecordStore.EditMove); unset, the form's settings decide.</summary>
public sealed record RecordInput(JsonObject? Data, string? Status, int? Version, int? FormVersion = null);

/// <summary>A group or org unit the person picked from the suggestions for an @«name» of a comment (type group | org_unit).</summary>
public sealed record MentionPick(string? Type, Guid Id);

/// <summary>A new comment: its text (a small markdown subset, rendered by the web; empty when it carries files), public
/// (default) or internal, the groups and units picked for its @«name»s and the files it carries (the writer's uploads).</summary>
public sealed record CommentInput(string? Body, string? Visibility = null, List<MentionPick>? Mentions = null, List<Guid>? Attachments = null);

/// <summary>The new text of a comment its author changes (and the groups picked for its @«name»s).</summary>
public sealed record CommentEditInput(string? Body, List<MentionPick>? Mentions = null);

/// <summary>A comment being written (or its text changed: <see cref="Edit"/>) as <see cref="RecordStore.CommentHook"/> sees it.</summary>
public sealed record CommentWrite(RecordRow Row, Guid CommentId, string Body, bool Internal, IReadOnlyList<MentionPick> Picks, bool Edit);

/// <summary>
/// Records of forms: the <see cref="IFormRecords"/> contract other modules use (the process engine saves task forms
/// through <see cref="Save"/> inside its own transaction) and the operations behind /api/forms/{id}/records.
/// </summary>
public sealed partial class RecordStore(
    Db db,
    FormStore forms,
    RecordSecurity security,
    FormValidator validator,
    AccessService access,
    AuditService audit,
    Securables securables,
    SettingsService settings,
    BlobStore blobStore,
    IEnumerable<IFormInquiries> inquiries,
    IEnumerable<ICaseSteps> caseSteps) : IFormRecords
{
    public const string Cols = """
        r.id, r.form_id, r.form_version, r.number, r.data, r.status, r.securable_id, r.owner_id, r.org_unit_id, r.process_instance_id,
        r.created_by, r.created_at, r.updated_by, r.updated_at, r.version, r.deleted_at, r.title, r.submitted_at, r.resolved_at
        """;

    public const string NamedCols = Cols + """
        , cu.display_name as created_by_name, uu.display_name as updated_by_name, ou.display_name as owner_name,
        (rs.id is not null and not rs.inherits) as unique_permissions
        """;

    public const string NamedJoins = """
        left join iam.securables rs on rs.id = r.securable_id
        left join iam.users cu on cu.id = r.created_by
        left join iam.users uu on uu.id = r.updated_by
        left join iam.users ou on ou.id = r.owner_id
        """;

    // ================================================================== IFormRecords

    public async Task<FormDefinition?> GetForm(Guid formId, int? version = null, CancellationToken ct = default) =>
        await forms.Get(formId, ct) is { } f ? await Definition(f, version, ct) : null;

    public async Task<FormDefinition?> GetFormByKey(string key, int? version = null, CancellationToken ct = default) =>
        await forms.GetByKey(key, ct) is { } f ? await Definition(f, version, ct) : null;

    private async Task<FormDefinition?> Definition(FormRow f, int? version, CancellationToken ct)
    {
        var v = version ?? f.CurrentVersion;
        if (v is null || await forms.Version(f.Id, v.Value, ct) is not { } s) return null;
        // other modules serve it to the people of a process (start and task forms), not to the form's designers: its
        // workflow without who, conditions and actions (WorkflowDef.ForReaders)
        return new FormDefinition(f.Id, f.Key, f.Title, v.Value, (JsonObject)WorkflowDef.ForReaders(s.Raw).DeepClone(), f.WorkspaceId, f.SecurableId, f.Kind);
    }

    public Task<JsonObject?> GetRecordData(Guid recordId, CancellationToken ct = default) =>
        db.One<JsonObject>("select data from forms.records where id = @recordId and deleted_at is null", new { recordId }, ct);

    public async Task<JsonObject> ForReader(UserContext who, Guid formId, int? version, Guid? recordId, JsonObject data, CancellationToken ct = default)
    {
        if (who.IsSystem) return FormValidator.Clone(data);
        var form = await forms.Get(formId, ct) ?? throw ApiException.NotFound("فرم پیدا نشد.");
        var current = (await forms.Current(form, ct)).Parsed;
        // a record is read by the version it was saved under, as on its page — not by the version of the step showing it (a
        // step created after a publish is bound to the newer version, while the case record keeps its own)
        var record = recordId is { } rid
            ? await db.One<(Guid? FormId, int FormVersion, Guid? SecurableId)>("select form_id, form_version, securable_id from forms.records where id = @rid", new { rid }, ct)
            : default;
        var own = record.FormId == formId ? record.FormVersion : version;
        var schema = own is { } v && await forms.Version(formId, v, ct) is { } s ? s.Parsed : current;
        var perms = await security.RecordPerms(who, form, record.SecurableId, ct);
        // field access of that version and of the current one, as the record page reads a record of an older version
        return RecordSecurity.ForReader(data, schema, current, perms.Has(Perm.ViewSensitive), await security.FieldAccess(who, schema, current, ct), []);
    }

    public async Task<IReadOnlySet<string>> SensitiveKeys(string formKey, CancellationToken ct = default)
    {
        // every form that had the key, a deleted one too: the data it captured may still be around
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var form in await forms.RulesOf([], [formKey], ct))
            if (form.CurrentVersion is not null) keys.UnionWith(await security.SensitiveInAnyVersion(form, (await forms.Current(form, ct)).Parsed, ct));
        return keys;
    }

    public async Task<FormReading> ReadThrough(UserContext who, IReadOnlyCollection<FormRead> reads, JsonObject data, CancellationToken ct = default)
    {
        var ids = reads.Select(r => r.FormId).OfType<Guid>().ToHashSet();
        var keys = reads.Where(r => r.FormId is null).Select(r => r.FormKey).OfType<string>().ToHashSet(StringComparer.Ordinal);
        // a form never published captured nothing: its draft has no rules yet
        var found = (await forms.RulesOf(ids, keys, ct)).Where(f => f.CurrentVersion is not null).ToList();
        var sensitive = new HashSet<string>(StringComparer.Ordinal);
        var currents = new Dictionary<Guid, ParsedSchema>();
        foreach (var form in found)
        {
            currents[form.Id] = (await forms.Current(form, ct)).Parsed;
            sensitive.UnionWith(await security.SensitiveInAnyVersion(form, currents[form.Id], ct));
        }
        var result = FormValidator.Clone(data);
        var masked = new HashSet<string>(StringComparer.Ordinal);
        if (who.IsSystem || result.Count == 0 || found.Count == 0) return new FormReading(result, masked, sensitive);

        var recordIds = reads.Select(r => r.RecordId).OfType<Guid>().Distinct().ToArray();
        var records = recordIds.Length == 0 ? [] : (await db.Query<(Guid Id, Guid FormId, int FormVersion, Guid? SecurableId)>(
            "select id, form_id, form_version, securable_id from forms.records where id = any(@recordIds)", new { recordIds }, ct)).ToDictionary(r => r.Id);
        var done = new HashSet<(Guid Form, int? Version, Guid? Securable)>();
        foreach (var read in reads)
            foreach (var form in found.Where(f => read.FormId is { } id ? f.Id == id : f.Key == read.FormKey))
            {
                // a record is read by the version it was saved under, as on its page (ForReader); a record of another form
                // tells nothing about this one
                var record = read.RecordId is { } rid && records.TryGetValue(rid, out var r) && r.FormId == form.Id ? r : default;
                var version = record.FormId == form.Id ? record.FormVersion : read.Version;
                if (!done.Add((form.Id, version, record.SecurableId))) continue;
                var current = currents[form.Id];
                var schema = version is { } v && await forms.Version(form.Id, v, ct) is { } s ? s.Parsed : current;
                var perms = await security.RecordPerms(who, form, record.SecurableId, ct);
                var maskedHere = new List<string>();
                result = RecordSecurity.ForReader(result, schema, current, perms.Has(Perm.ViewSensitive), await security.FieldAccess(who, schema, current, ct), maskedHere);
                masked.UnionWith(maskedHere);
            }
        masked.RemoveWhere(k => !result.ContainsKey(k));
        return new FormReading(result, masked, sensitive);
    }

    public IReadOnlyDictionary<string, string[]> Validate(JsonObject schema, JsonObject data, IReadOnlyDictionary<string, string>? fieldStates)
    {
        var parsed = ParsedSchema.Parse((JsonObject)schema.DeepClone());
        var normalized = FormValidator.Clone(data);
        foreach (var f in parsed.Fields)
            if (data.TryGetPropertyValue(f.Key, out var v) && !FieldTypes.Computed.Contains(f.Type)) normalized[f.Key] = ValueNormalizer.Normalize(f, v);
        normalized = validator.ApplyCalcs(parsed, normalized);
        return validator.Validate(parsed, normalized, fieldStates);
    }

    public IReadOnlyList<FormField> Fields(JsonObject schema) =>
        ParsedSchema.Parse((JsonObject)schema.DeepClone()).Fields
            .Select(f => new FormField(f.Key, f.Label, f.Type, f.Sensitive, f.IsMultiple, (f.Options ?? []).Select(o => (o.Value, o.Label)).ToList()))
            .ToList();

    public Task<RecordSaveResult> Save(NpgsqlTransaction tx, UserContext who, Guid formId, int version, Guid? recordId, JsonObject data,
        RecordSaveOptions options, CancellationToken ct = default) =>
        SaveCore(tx, who, formId, version, recordId, data, options, SaveMode.Write, ct);

    /// <summary>How <see cref="SaveCore"/> runs. <c>Write</c> saves. <c>DryRun</c> (import previews, rolled back by the
    /// caller) writes the row so later rows see it in unique checks, but takes no number (the numbering counter is not
    /// locked) and writes no files, history or audit. <c>Check</c> writes nothing and returns the data masked and
    /// trimmed for the person, like the record page.</summary>
    internal enum SaveMode { Write, DryRun, Check }

    /// <remarks>A person's save makes the external inquiries it needs through <see cref="RecordSaveOptions.Inquiries"/>
    /// (<see cref="FormInquiryRun"/>: throws <see cref="FormInquiriesDue"/> until they are made outside the transaction);
    /// without a run a save that needs one is refused (<see cref="ApplyInquiries"/>).</remarks>
    internal async Task<RecordSaveResult> SaveCore(NpgsqlTransaction tx, UserContext who, Guid formId, int version, Guid? recordId, JsonObject data,
        RecordSaveOptions options, SaveMode mode, CancellationToken ct = default, RecordMove? move = null)
    {
        var c = tx.Connection!;
        var form = await forms.Get(formId, ct, tx) ?? throw ApiException.NotFound("فرم پیدا نشد.");
        // nothing is written into an archived workspace: the API, imports, processes and automation all save through here
        if (mode != SaveMode.Check) await forms.RequireWritable(form, tx, ct);
        RecordRow? existing = null;
        if (recordId is { } rid)
        {
            existing = await c.QueryFirstOrDefaultAsync<RecordRow>(tx.Cmd($"select {Cols} from forms.records r where r.id = @rid and r.form_id = @formId for update", new { rid, formId }, ct));
            if (existing is null || existing.DeletedAt is not null) throw ApiException.NotFound("رکورد پیدا نشد.");
            if (options.ExpectedVersion is { } ev && ev != existing.Version)
                throw new ApiException(409, "version_conflict", "این رکورد را شخص دیگری در این فاصله تغییر داده است؛ صفحه را دوباره بارگذاری کنید.")
                { Extra = new { version = existing.Version } };
            version = existing.FormVersion;
        }
        var status = options.Status is "draft" or "submitted" or "archived" ? options.Status : "submitted";
        if (existing is not null && existing.Status != "draft" && status == "draft")
            throw ApiException.BadRequest("رکورد ثبت‌شده به پیش‌نویس برنمی‌گردد.");

        // whether the person may write the record is decided before anything of it is: a move (below) tells why the record
        // would not move only to someone who may edit it
        var current = (await forms.Current(form, ct)).Parsed;
        Perm perms = Perms.All;
        if (!who.IsSystem) perms = await security.RecordPerms(who, form, existing?.SecurableId, ct);
        if (!options.SkipPermissionCheck && !who.IsSystem)
        {
            if (existing is null) await security.DemandCreate(who, form, ct);
            else
            {
                if (!await security.Can(who, form, current, existing.Id, Perm.EditItems, tx, ct))
                    throw ApiException.Forbidden("اجازهٔ ویرایش این رکورد را ندارید.");
                if (existing.ProcessInstanceId is not null && !perms.Has(Perm.ManageLists))
                    throw ApiException.Forbidden("این رکورد به یک پرونده متصل است و از کارتابل ویرایش می‌شود.");
                // … and never by a person an open step of its case is about: its managers are others (StepSubject)
                if (await security.AboutThem(who, existing, ct)) throw StepSubject.Refusal();
            }
        }

        // a move to the current version (RecordStore.Upgrade): the data as that version holds it, decided under the record's lock
        var moving = move is not null && existing is not null ? await PrepareMove(tx, who, form, existing, move, options, ct) : null;
        if (moving is not null) version = moving.To;
        var (raw, schema) = await forms.Version(formId, version, ct, tx) ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        // only the system's own data (service tasks, scripts) writes hidden fields: SkipPermissionCheck says the engine
        // authorised a person to write this record, the data is still theirs. Files others uploaded may still be attached
        // in the engine's saves (a task form shows the case's files from the process variables).
        var trusted = who.IsSystem;
        var engine = who.IsSystem || options.SkipPermissionCheck;

        var canViewSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        var fieldAccess = await security.FieldAccess(who, schema, current, ct);
        var states = RecordSecurity.MergeStates(options.FieldStates, fieldAccess);
        // the person and the day the form's expressions read: defaults, conditions, calculations and rules are decided here
        // for the person saving (the browser only previewed them); the directory is read only when an expression reads the person
        var context = FormValidator.NeedsPerson(schema) ? await ExprContext.Load(c, tx, who, ct) : ExprContext.Anonymous();

        // ---- values: normalize what the person may change, keep the rest
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        // a new record starts with the defaults decided for its creator (default expressions are evaluated once, here)
        var baseData = existing is null ? validator.Defaults(schema, context) : moving?.Data ?? FormValidator.Clone(existing.Data);
        // a new record starts in the workflow's initial status, as a default does (RecordWorkflow)
        if (existing is null) RecordWorkflow.Seed(current, schema, baseData);
        var candidate = FormValidator.Clone(baseData);
        var maskedKept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in schema.Fields)
        {
            if (!data.TryGetPropertyValue(f.Key, out var incoming) || FieldTypes.Computed.Contains(f.Type)) continue;
            if (f.Type == "hidden" && !trusted) continue;
            // sensitive in the record's version or made so by the current one: the person saw it masked (ForReader) — a record
            // being moved, by the definition of the version it is moved from too
            if (!canViewSensitive && RecordSecurity.SensitiveDef(f, current.Field(f.Key)) is { } secret)
            {
                if (existing is not null && (RecordSecurity.IsMaskOf(secret, incoming, baseData[f.Key])
                        || (moving?.FromSchema.Field(f.Key) is { Sensitive: true } was && RecordSecurity.IsMaskOf(was, incoming, baseData[f.Key]))))
                { maskedKept.Add(f.Key); continue; }
                // a mask that is not this record's (stale page, another record) is never stored as the value
                if (RecordSecurity.LooksMasked(incoming)) { errors.TryAdd(f.Key, [$"«{f.Label}» را دوباره وارد کنید."]); continue; }
            }
            var value = ValueNormalizer.Normalize(f, incoming);
            if (f.Type == "grid")
            {
                // hidden cells and masked sensitive cells keep the stored values of their own rows
                var (rows, gridError) = GridCells.Merge(f, value, baseData[f.Key], protectHidden: !trusted, protectSensitive: !canViewSensitive,
                    (moving?.FromSchema ?? current).Field(f.Key));
                if (gridError is not null) { errors.TryAdd(f.Key, [gridError]); continue; }
                value = rows;
            }
            candidate[f.Key] = value;
        }
        // Records a lookup newly points to, read as the person reads them (ReadSource): they fill fields of this form and give
        // lookupValue its columns. Values derive from the data as calculations do (Derive), whichever pass decides the modes.
        var stored = existing is null ? null : baseData;
        var picks = new Dictionary<(string Field, string Value), LookupPick>();
        var read = "";
        JsonObject Derive(JsonObject d) => validator.ApplyCalcs(schema, ApplyPicks(schema, d, stored, picks), context);
        // The records are read with the values the record will hold (PickQueries on the derived data) — the field a lookup
        // depends on as it is filled or calculated, and once more after a pass restores fields the person may not change —
        // until reading again would read nothing else (a lookup may depend on a field another one fills): what a lookup fills
        // and gives lookupValue always comes from the record ResolveReferences then resolves it to.
        var reading = schema.Fields.Count(schema.ReadsSource);
        async Task Pick()
        {
            for (var round = 0; reading > 0 && round <= reading; round++)
            {
                var query = PickQueries(schema, Derive(candidate), stored);
                if (query.Key == read) return;
                picks = await ReadPicks(tx, who, schema, query, ct);
                read = query.Key;
            }
        }
        await Pick();
        // Modes (visible, read-only) are decided on data in which the fields the person may not change hold their stored
        // values: a changed field that is not editable is restored and the modes decided again, until nothing changes, so
        // the person's value of a locked field never unlocks or shows another field.
        for (var pass = 0; pass <= schema.Entries.Count; pass++)
        {
            var scope = FormValidator.Scope(schema, Derive(candidate), context);
            var restored = false;
            foreach (var e in schema.Entries)
            {
                var f = e.Field;
                if (FieldTypes.Computed.Contains(f.Type) || f.Type == "hidden" || f.FilledBy is not null) continue;
                if (JsonNode.DeepEquals(candidate[f.Key], baseData[f.Key])) continue;
                if (validator.Mode(e, scope, states).Editable) continue;
                Restore(candidate, baseData, f.Key);
                restored = true;
            }
            if (!restored) break;
            // a restored field may be one a lookup depends on, or the lookup itself
            await Pick();
        }
        var final = Derive(candidate);
        foreach (var f in schema.Fields.Where(f => f.Type == "autonumber")) Restore(final, baseData, f.Key);
        if (existing is null) foreach (var key in final.Select(x => x.Key).ToList()) if (schema.Field(key) is null) final.Remove(key);
        // the form's workflow (its current version's): the status field moves only along a transition the person may take
        var (flow, refusal, denied) = await RecordWorkflow.Check(db, access, who, current, schema, existing, final, errors, ct, status);

        var changedKeys = final.Select(x => x.Key).Concat(baseData.Select(x => x.Key)).Distinct()
            .Where(k => existing is null || !JsonNode.DeepEquals(baseData[k], final[k])).ToHashSet(StringComparer.Ordinal);
        await ResolveReferences(tx, who, engine, schema, final, existing?.Id, changedKeys, errors, ct, stored);
        if (status != "draft")
            foreach (var (k, v) in validator.Validate(schema, final, states, maskedKept, context)) errors.TryAdd(k, v);
        // rules over other records — uniqueness, the named checks, then the external inquiries — once the record itself is
        // valid; a check does not answer for sensitive values the person may not read (no silent oracle on them)
        var skipSensitive = mode == SaveMode.Check && !canViewSensitive;
        if (errors.Count == 0 && status != "draft")
            await CheckUnique(tx, who, formId, existing, schema, final, status, errors, ct, skipSensitive, current);
        if (errors.Count == 0 && status != "draft")
            await RunChecks(tx, who, form, existing, schema, current, final, mode, errors, ct, skipSensitive);
        if (errors.Count == 0 && status != "draft")
            ApplyInquiries(who, form, options.Inquiries, existing, schema, current, baseData, final, errors, skipSensitive);
        // a transition refused to the person: the code running this transaction audits it once it rolled back
        if (errors.Count > 0 && denied is { } d && existing is not null)
            throw new TransitionRefused(errors, refusal!, existing.Id, form.WorkspaceId, new
            {
                form = form.Key, number = existing.Number, transition = d.Transition.Id, label = d.Transition.Label, from = d.From, to = d.To, reason = refusal,
            });
        if (errors.Count > 0) throw refusal is null ? ApiException.Validation(errors) : ApiException.Validation(errors, refusal);

        // ---- number, title, search
        string? number = existing?.Number;
        if (number is null && status != "draft" && mode == SaveMode.Write) number = await NumberFor(tx, form, options.CaseNumber, ct);
        if (number is not null)
            foreach (var f in schema.Fields.Where(f => f.Type == "autonumber")) final[f.Key] = number;
        if (mode == SaveMode.Check)
        {
            var shown = RecordSecurity.ForReader(final, schema, current, canViewSensitive, fieldAccess, []);
            return new RecordSaveResult(existing?.Id ?? Guid.Empty, number, existing?.Version ?? 0, shown);
        }
        // a record of an older version: what the current version made sensitive or hidden stays out of title and search
        var title = ValueText.Title(schema.Settings.TitleTemplate, schema, final, number, current);
        var search = ValueText.Search(schema, final, number, title, current);

        // ---- write
        var id = existing?.Id ?? Uuid7.New();
        var by = who.User?.Id;
        int newVersion;
        if (existing is null)
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.records (id, form_id, form_version, number, data, status, owner_id, org_unit_id, process_instance_id,
                  created_by, updated_by, title, search, submitted_at, resolved_at)
                values (@id, @formId, @version, @number, @data, @status, @by, @unit, @pid, @by, @by, @title, core.fa_tsv(@search),
                  case when @status <> 'draft' then now() end, case when @resolved then now() end)
                """, new { id, formId, version, number, data = new Jsonb(final), status, by, unit = who.User?.OrgUnitId, pid = options.ProcessInstanceId, title, search,
                    resolved = flow?.Resolved == true }, ct));
            newVersion = 1;
        }
        else
        {
            newVersion = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                update forms.records set data = @data, status = @status, number = coalesce(number, @number), title = @title,
                  search = core.fa_tsv(@search), updated_by = @by, updated_at = now(), version = version + 1,
                  process_instance_id = coalesce(process_instance_id, @pid), form_version = @formVersion,
                  submitted_at = coalesce(submitted_at, case when @status <> 'draft' then now() end),
                  resolved_at = case @resolve when 'set' then coalesce(resolved_at, now()) when 'clear' then null else resolved_at end
                where id = @id returning version
                """, new { id, data = new Jsonb(final), status, number, title, search, by, pid = options.ProcessInstanceId, formVersion = version,
                    resolve = flow?.Resolved switch { true => "set", false => "clear", _ => "keep" } }, ct));
        }
        if (mode == SaveMode.DryRun) return new RecordSaveResult(id, number, newVersion, final);
        await SyncFiles(tx, id, schema, final, ct);

        // ---- history and audit
        var changes = Diff(existing?.Data, final);
        if (existing is not null && existing.Status != status) changes["$status"] = new JsonObject { ["from"] = existing.Status, ["to"] = status };
        if (moving is not null) changes[VersionKey] = new JsonObject { ["from"] = moving.From, ["to"] = moving.To };
        // a transition from a stored value that is none of the workflow's statuses (a record saved before it, or with an
        // option the field no longer has) leaves the initial status: the history row says so beside the stored value, so
        // the actions after the transition (status rules, TriggerMatch) run for it as for any record
        if (flow is { Transition: not null, From: { } left } && current.Workflow is { } workflow && changes[workflow.Field] is JsonObject moved
            && J.Text(moved["from"]) != left)
            moved["fromStatus"] = left;
        if (existing is null || changes.Count > 0)
        {
            var action = existing is null ? "create"
                : moving is not null && (!moving.Edit || !Edited(schema, baseData, final, existing.Status != status)) ? "upgrade"
                : changes.Count == 1 && changes.ContainsKey("$status") ? "status" : "update";
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_history (record_id, version, action, changes, changed_by) values (@id, @newVersion, @action, @changes, @by)
                """, new { id, newVersion, action, changes = new Jsonb(changes), by }, ct));
            await audit.Write(who, existing is null ? "record.created" : "record." + action switch { "status" => "status_changed", "upgrade" => "upgraded", _ => "updated" },
                "record", id.ToString(),
                new { form = form.Key, number, status, version = newVersion, fields = changes.Select(x => x.Key).ToArray(), process = options.ProcessInstanceId,
                    transition = flow?.Transition?.Id },
                form.WorkspaceId, tx, ct);
        }
        return new RecordSaveResult(id, number, newVersion, final);
    }

    // ================================================================== save helpers

    /// <summary>Whether a save changed what the person may change — a value of a field they fill, or the status — over
    /// <paramref name="before"/> (a moved record's data: a move with no edit of its own is told as «upgrade»).</summary>
    private static bool Edited(ParsedSchema schema, JsonObject before, JsonObject after, bool status) =>
        status || schema.Fields.Any(f => !FieldTypes.Computed.Contains(f.Type) && !(FormValidator.Empty(before[f.Key]) && FormValidator.Empty(after[f.Key]))
                                         && !JsonNode.DeepEquals(before[f.Key], after[f.Key]));

    private static void Restore(JsonObject target, JsonObject source, string key)
    {
        if (source.TryGetPropertyValue(key, out var v)) target[key] = v?.DeepClone();
        else target.Remove(key);
    }

    private static JsonObject Diff(JsonObject? before, JsonObject after)
    {
        var changes = new JsonObject();
        var keys = new HashSet<string>(after.Select(x => x.Key), StringComparer.Ordinal);
        if (before is not null) foreach (var (k, _) in before) keys.Add(k);
        foreach (var k in keys.Order(StringComparer.Ordinal))
        {
            var from = before?[k];
            var to = after[k];
            if (FormValidator.Empty(from) && FormValidator.Empty(to)) continue;
            if (JsonNode.DeepEquals(from, to)) continue;
            changes[k] = new JsonObject { ["from"] = from?.DeepClone(), ["to"] = to?.DeepClone() };
        }
        return changes;
    }

    /// <summary>
    /// The highest sequence a record of the form <c>@form</c> has after a pattern's head <c>@head</c> («1405-», «CL-1405-»):
    /// read from the index of the numbers' heads and sequences (0193_forms_number_seq) — one entry, not every record of the
    /// form, while the form's numbers wait on its lock. A head that ends in a digit (a prefix «R2», no year) is not a
    /// number's head there: the records themselves are read (<c>@length</c>, <c>@from</c>: the head's length and the
    /// position after it).
    /// </summary>
    internal static string HighestSql(string head) => head.Length > 0 && char.IsAsciiDigit(head[^1])
        ? """
          select max(substr(number, @from)::bigint) from forms.records
          where form_id = @form and left(number, @length) = @head and substr(number, @from) ~ '^[0-9]{1,18}$'
          """
        : """
          select max(forms.number_seq(number)) from forms.records
          where form_id = @form and number is not null and forms.number_head(number) = @head and forms.number_seq(number) is not null
          """;

    /// <summary>How many numbers a case may offer its record (<see cref="RecordSaveOptions.CaseNumber"/>) before the record
    /// takes the form's own: the second is past every number of the form in its pattern, so it is free.</summary>
    private const int CaseNumberOffers = 3;

    /// <summary>
    /// The number a record takes when it is first submitted. The record a case creates takes the case's number
    /// (<see cref="RecordSaveOptions.CaseNumber"/>), so that people see one number for the case and its record wherever the
    /// record is listed, shown, searched or printed — unless the form has a record with it (two processes on one form, or a
    /// process numbered in the pattern of the form's own numbering, whose records may be thousands ahead): a case being
    /// started then moves its numbering past the highest number of the form in its pattern and offers the one after, which no
    /// record has (so the case and its record keep one number, and no number of a record is a case's of another record); a
    /// case already started offers its own once, and when a record has it the record takes the form's own. Every other
    /// record (saved outside a process, imported, a draft submitted, a step's own record) takes the form's next number as
    /// before, past any number a record of the form has: its counter goes on after the highest of its pattern. The numbers
    /// of one form are given one transaction at a time (a lock until commit), so a number found free is still free when the
    /// record is written; the unique index of a form's numbers stays the guarantee. A form whose numbering is off gives none
    /// of its own.
    /// </summary>
    private async Task<string?> NumberFor(NpgsqlTransaction tx, FormRow form, Func<long?, Task<string?>>? caseNumber, CancellationToken ct)
    {
        var n = form.LiveSettings.Numbering;
        if (caseNumber is null && !n.Enabled) return null;
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@key, 0))", new { key = $"forms.numbers:{form.Id}" }, ct));
        Task<bool> Taken(string number) => c.ExecuteScalarAsync<bool>(tx.Cmd(
            "select exists(select 1 from forms.records where form_id = @form and number = @number)", new { form = form.Id, number }, ct));
        async Task<long> Highest(string head) => await c.ExecuteScalarAsync<long?>(tx.Cmd(HighestSql(head),
            new { form = form.Id, head, length = head.Length, from = head.Length + 1 }, ct)) ?? 0;
        if (caseNumber is not null)
        {
            long? past = null;
            for (var i = 0; i < CaseNumberOffers && await caseNumber(past) is { } offered; i++)
            {
                if (!await Taken(offered)) return offered;
                // a record has it: the case's next number is past the highest of the form in the pattern of the one offered
                var digits = offered.Length - offered.TrimEnd("0123456789".ToCharArray()).Length;
                if (digits is 0 or > 18) break;
                past = await Highest(offered[..^digits]);
            }
        }

        if (!n.Enabled) return null;
        var (jy, _, _) = Jalali.Parts(DateTime.UtcNow);
        var scope = n.Yearly ? $"form:{form.Id}:{jy}" : $"form:{form.Id}";
        var head = n.Prefix + (n.Yearly ? jy + "-" : "");
        Task<long> Next() => c.ExecuteScalarAsync<long>(tx.Cmd("""
            insert into core.counters (scope, value) values (@scope, 1)
            on conflict (scope) do update set value = core.counters.value + 1
            returning value
            """, new { scope }, ct));
        string Format(long seq) => head + seq.ToString(CultureInfo.InvariantCulture).PadLeft(n.Digits, '0');
        var next = Format(await Next());
        if (!await Taken(next)) return next;
        // cases took numbers of the form's own pattern: on after the highest a record of the form has
        var highest = await Highest(head);
        await c.ExecuteAsync(tx.Cmd("update core.counters set value = greatest(value, @highest) where scope = @scope", new { scope, highest }, ct));
        return Format(await Next());
    }

    /// <summary>Text compared for uniqueness and lookups (ids of people, values of lookups).</summary>
    public static string? KeyText(FieldDef f, JsonNode? v) => f.Type switch
    {
        "user" or "group" or "orgUnit" => v is JsonObject o ? J.Str(o, "id") : null,
        "lookup" => v is JsonObject l ? J.Text(l["value"]) : J.Text(v),
        _ => J.Text(v),
    };

    /// <summary>The <see cref="KeyText"/> of each record of a lookup (one for a lookup of one record), in order; a value
    /// that names none reads as null.</summary>
    public static List<string?> KeyTexts(FieldDef f, JsonNode? v) =>
        FormValidator.Empty(v) ? [] : f.Multiple && v is JsonArray items ? items.Select(x => KeyText(f, x)).ToList() : [KeyText(f, v)];

    private static IEnumerable<(FieldDef Field, JsonObject Holder, string ErrorKey, string Prefix)> Slots(ParsedSchema schema, JsonObject data)
    {
        foreach (var f in schema.Fields)
        {
            if (f.Type != "grid") { yield return (f, data, f.Key, ""); continue; }
            if (data[f.Key] is not JsonArray rows) continue;
            for (var i = 0; i < rows.Count; i++)
                if (rows[i] is JsonObject row)
                    foreach (var c in f.Components ?? []) yield return (c, row, f.Key, $"ردیف {FormValidator.FaNum(i + 1)}: ");
        }
    }

    /// <summary>People, groups, units, files and lookups refer to rows of the database: check they exist (and that files
    /// belong to the person), and take names and labels from the database rather than from the browser.</summary>
    private async Task ResolveReferences(NpgsqlTransaction tx, UserContext who, bool trusted, ParsedSchema schema, JsonObject data, Guid? recordId,
        IReadOnlySet<string> changed, Dictionary<string, string[]> errors, CancellationToken ct, JsonObject? stored = null)
    {
        var c = tx.Connection!;
        // values the person did not change are kept as stored (a since-deleted user does not block editing other fields)
        var slots = Slots(schema, data).Where(s => changed.Contains(s.ErrorKey)).ToList();
        void Error(string key, string message) => errors.TryAdd(key, [message]);

        // ---- people, groups, units
        var ids = new Dictionary<string, HashSet<Guid>> { ["user"] = [], ["group"] = [], ["org_unit"] = [] };
        IEnumerable<JsonObject> Principals(JsonNode? v) => v is JsonArray a ? a.OfType<JsonObject>() : v is JsonObject o ? [o] : [];
        foreach (var s in slots.Where(s => FieldTypes.Principals.Contains(s.Field.Type)))
            foreach (var p in Principals(s.Holder[s.Field.Key]))
                if (Guid.TryParse(J.Str(p, "id"), out var g) && ids.TryGetValue(J.Str(p, "type") ?? "", out var set)) set.Add(g);
        var names = new Dictionary<Guid, string>();
        if (ids["user"].Count > 0)
            foreach (var (id, name) in await c.QueryAsync<(Guid, string)>(tx.Cmd("select id, display_name from iam.users where id = any(@ids) and deleted_at is null", new { ids = ids["user"].ToArray() }, ct))) names[id] = name;
        if (ids["group"].Count > 0)
            foreach (var (id, name) in await c.QueryAsync<(Guid, string)>(tx.Cmd("select id, name from iam.groups where id = any(@ids) and deleted_at is null", new { ids = ids["group"].ToArray() }, ct))) names[id] = name;
        if (ids["org_unit"].Count > 0)
            foreach (var (id, name) in await c.QueryAsync<(Guid, string)>(tx.Cmd("select id, name from iam.org_units where id = any(@ids) and deleted_at is null", new { ids = ids["org_unit"].ToArray() }, ct))) names[id] = name;
        foreach (var s in slots.Where(s => FieldTypes.Principals.Contains(s.Field.Type)))
        {
            var v = s.Holder[s.Field.Key];
            if (FormValidator.Empty(v)) continue;
            foreach (var p in Principals(v))
            {
                if (Guid.TryParse(J.Str(p, "id"), out var g) && names.TryGetValue(g, out var name)) p["name"] = name;
                else Error(s.ErrorKey, $"{s.Prefix}مورد انتخاب‌شده در «{s.Field.Label}» پیدا نشد.");
            }
            // one person, group or unit is an object; only "users" holds a list, and a list of objects only (a text among
            // them names no one: a name an import could not resolve, or one sent by hand)
            if (s.Field.Type == "users" ? v is not JsonArray list || list.Any(x => x is not JsonObject) : v is not JsonObject)
                Error(s.ErrorKey, $"{s.Prefix}مقدار «{s.Field.Label}» درست نیست.");
        }

        // ---- files
        IEnumerable<JsonObject> FileRefs(JsonNode? v) => v is JsonArray a ? a.OfType<JsonObject>() : v is JsonObject o ? [o] : [];
        var blobIds = slots.Where(s => FieldTypes.Files.Contains(s.Field.Type))
            .SelectMany(s => FileRefs(s.Holder[s.Field.Key])).Select(o => Guid.TryParse(J.Str(o, "id"), out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty).Distinct().ToArray();
        if (blobIds.Length > 0 || slots.Any(s => FieldTypes.Files.Contains(s.Field.Type) && !FormValidator.Empty(s.Holder[s.Field.Key])))
        {
            var blobs = (await c.QueryAsync<BlobRow>(tx.Cmd("select id, file_name, size, content_type, created_by from core.blobs where id = any(@blobIds)", new { blobIds }, ct)))
                .ToDictionary(b => b.Id);
            var attached = recordId is { } rid
                ? (await c.QueryAsync<Guid>(tx.Cmd("select blob_id from forms.record_files where record_id = @rid", new { rid }, ct))).ToHashSet()
                : [];
            foreach (var s in slots.Where(s => FieldTypes.Files.Contains(s.Field.Type)))
            {
                var v = s.Holder[s.Field.Key];
                if (FormValidator.Empty(v)) continue;
                // one file is an object; only "files" holds a list, of objects only
                if (s.Field.Type == "files" ? v is not JsonArray list || list.Any(x => x is not JsonObject) : v is not JsonObject)
                { Error(s.ErrorKey, $"{s.Prefix}مقدار «{s.Field.Label}» درست نیست."); continue; }
                foreach (var o in FileRefs(v))
                {
                    if (!Guid.TryParse(J.Str(o, "id"), out var bid) || !blobs.TryGetValue(bid, out var b)) { Error(s.ErrorKey, $"{s.Prefix}فایل «{s.Field.Label}» پیدا نشد."); continue; }
                    if (!trusted && !attached.Contains(bid) && b.CreatedBy != who.User?.Id) { Error(s.ErrorKey, $"{s.Prefix}فایل «{b.FileName}» را شما بارگذاری نکرده‌اید."); continue; }
                    if (!attached.Contains(bid) && !Accepts(s.Field, b)) { Error(s.ErrorKey, $"{s.Prefix}نوع فایل «{b.FileName}» برای «{s.Field.Label}» پذیرفته نیست."); continue; }
                    if (!attached.Contains(bid) && s.Field.MaxSizeMb is { } mb && b.Size > mb * 1024 * 1024)
                    { Error(s.ErrorKey, $"{s.Prefix}حجم فایل «{b.FileName}» بیش از {FormValidator.FaNum(mb)} مگابایت است."); continue; }
                    o["id"] = b.Id.ToString();
                    o["name"] = b.FileName;
                    o["size"] = b.Size;
                    o["contentType"] = b.ContentType;
                }
            }
        }

        // ---- lookups and options from other forms
        foreach (var s in slots.Where(s => s.Field.OptionsSource is not null && (s.Field.Type == "lookup" || FieldTypes.Choice.Contains(s.Field.Type))))
        {
            var v = s.Holder[s.Field.Key];
            if (FormValidator.Empty(v)) continue;
            var src = s.Field.OptionsSource!;
            var lookup = s.Field.Type == "lookup";
            List<string?> values = lookup ? KeyTexts(s.Field, v) : v is JsonArray arr ? arr.Select(J.Text).ToList() : [J.Text(v)];
            if (values.Any(x => x is null) || (lookup && s.Field.Multiple && v is not JsonArray))
            { Error(s.ErrorKey, $"{s.Prefix}مقدار «{s.Field.Label}» درست نیست."); continue; }
            // the records a lookup of several held before stay as stored: a person adds one without reading those others chose
            var kept = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            if (lookup && s.Field.Multiple && stored?[s.Field.Key] is JsonArray before)
                foreach (var o in before.OfType<JsonObject>())
                    if (KeyText(s.Field, o) is { } k) kept.TryAdd(k, o);
            var ask = values.Where(x => !kept.ContainsKey(x!)).Distinct().ToList();
            var byValue = new Dictionary<string, SourceOption>(StringComparer.Ordinal);
            if (ask.Count > 0)
            {
                var depends = src.DependsOnField is { Length: > 0 } df ? KeyText(schema.Field(df) ?? new FieldDef { Key = df }, s.Holder[df] ?? data[df]) : null;
                var found = await SourceOptions(c, tx, who, src, ask!, depends, null, 0, ct);
                if (found is null) { Error(s.ErrorKey, $"{s.Prefix}فهرست مرجع «{src.FormKey}» در دسترس نیست."); continue; }
                foreach (var o in found) byValue.TryAdd(o.Value, o);
                if (ask.Any(x => !byValue.ContainsKey(x!))) { Error(s.ErrorKey, $"{s.Prefix}مقدار «{s.Field.Label}» در فهرست مرجع پیدا نشد."); continue; }
            }
            if (!lookup) continue;
            // a lookup that takes values from its record (fill, the columns lookupValue reads) took them from the record the
            // save read with the values the record holds (PickQueries): a value that resolves to another record now (one
            // changed meanwhile) is refused, never stored with what another record filled
            static string? Points(JsonNode? x) => x is JsonObject o ? J.Str(o, "recordId") : null;
            if (ReferenceEquals(s.Holder, data) && schema.ReadsSource(s.Field)
                && (s.Field.Multiple ? ((JsonArray)v!).ToList() : [v]).Any(x => KeyText(s.Field, x) is { } k && !kept.ContainsKey(k)
                    && Points(x) != byValue[k].RecordId.ToString()))
            {
                Error(s.ErrorKey, $"رکوردی که «{s.Field.Label}» به آن اشاره می‌کند در این فاصله تغییر کرد؛ «{s.Field.Label}» را دوباره انتخاب کنید.");
                continue;
            }
            JsonObject Ref(JsonNode? sent, string value)
            {
                if (kept.TryGetValue(value, out var old)) return (JsonObject)old.DeepClone();
                var hit = byValue[value];
                var o = new JsonObject { ["value"] = hit.Value, ["label"] = hit.Label, ["recordId"] = hit.RecordId.ToString() };
                // the chosen record's columns expressions read (lookupValue): taken by ApplyPicks from the source as the
                // person reads it — the normalizer never keeps what a browser sends there
                if (sent is JsonObject so && so["fields"] is JsonObject fields && J.Str(so, "recordId") == o["recordId"]!.GetValue<string>())
                    o["fields"] = fields.DeepClone();
                return o;
            }
            s.Holder[s.Field.Key] = s.Field.Multiple
                ? new JsonArray(((JsonArray)v!).Select(x => (JsonNode?)Ref(x, KeyText(s.Field, x)!)).ToArray())
                : Ref(v, values[0]!);
        }
    }

    private sealed class BlobRow
    {
        public Guid Id { get; set; }
        public string FileName { get; set; } = "";
        public long Size { get; set; }
        public string ContentType { get; set; } = "";
        public Guid? CreatedBy { get; set; }
    }

    private static bool Accepts(FieldDef f, BlobRow b)
    {
        var accept = f.Accept ?? (f.Type is "image" or "signature" ? "image/*" : null);
        if (string.IsNullOrWhiteSpace(accept)) return true;
        var ext = Path.GetExtension(b.FileName).ToLowerInvariant();
        foreach (var raw in accept.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var a = raw.ToLowerInvariant();
            if (a.StartsWith('.') && a == ext) return true;
            if (a.EndsWith("/*", StringComparison.Ordinal) && b.ContentType.StartsWith(a[..^1], StringComparison.OrdinalIgnoreCase)) return true;
            if (a.Contains('/') && string.Equals(a, b.ContentType.Split(';')[0].Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public sealed record SourceOption(string Value, string Label, Guid RecordId);

    /// <summary>jsonb scalar as text (#>> '{}').</summary>
    private const string AsText = "#>> '{}'";

    /// <summary>
    /// Options taken from the records of another form (lookups, cascading selects). With <paramref name="values"/> only
    /// those values are looked up (saving: existence; display: labels); with <paramref name="reader"/> the records the
    /// person may read (security-trimmed), filtered by <paramref name="q"/>. Null when the source form is missing.
    /// </summary>
    public async Task<List<SourceOption>?> SourceOptions(NpgsqlConnection? conn, NpgsqlTransaction? tx, UserContext? reader, OptionsSourceDef src,
        IReadOnlyList<string>? values, string? dependsValue, string? q, int limit, CancellationToken ct)
    {
        var form = await forms.GetByKey(src.FormKey, ct);
        if (form?.CurrentVersion is null) return null;
        var schema = (await forms.Current(form, ct)).Parsed;
        // the source's fields the reader may not probe: its sensitive fields (without ViewSensitive there) and the fields
        // hidden from them — neither the filter nor the cascade may read them (the designer of another form picks both)
        var canSensitive = reader is null || reader.IsSystem || (await access.Effective(reader, form.SecurableId, ct)).Has(Perm.ViewSensitive);
        var hidden = reader is null ? [] : (await security.FieldAccess(reader, schema, ct)).Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        bool Readable(FieldDef f) => (!f.Sensitive || canSensitive) && !hidden.Contains(f.Key);
        // on the records of older versions, what was hidden from the reader or sensitive there reads as empty — for the
        // options themselves (value and label) sensitive there whoever asks, as lookups never take sensitive values
        var guard = reader is null ? VersionGuard.None : await security.Guard(reader, form, schema, canSensitive, ct);
        var offered = await security.Guard(reader ?? UserContext.System(), form, schema, canSensitive: false, ct);
        string? Text(string key, VersionGuard g) => key switch
        {
            "$number" => "r.number",
            "$title" => "r.title",
            "$id" => "r.id::text",
            _ => schema.Field(key) is { } f && Readable(f)
                ? g.Wrap(f.Key, f.Type is "user" or "group" or "orgUnit" or "lookup" ? RecordSecurity.FieldSql(f, "r.data").Sql : $"(r.data->>{RecordSecurity.Lit(f.Key)})")
                : null,
        };
        var valueSql = Text(src.ValueField, offered);
        var labelField = schema.Field(src.LabelField);
        if (valueSql is null || (src.LabelField is { Length: > 0 } lf && lf[0] != '$' && (labelField is null || !Readable(labelField)))) return null;
        if (schema.Field(src.ValueField)?.Sensitive == true || labelField?.Sensitive == true) return null;
        var labelSql = src.LabelField switch
        {
            "$number" => "to_jsonb(r.number)",
            "$title" => "to_jsonb(r.title)",
            _ when labelField is not null => offered.Wrap(labelField.Key, $"(r.data->{RecordSecurity.Lit(labelField.Key)})"),
            _ => "to_jsonb(" + valueSql + ")",
        };
        var args = new DynamicParameters();
        args.Add("formId", form.Id);
        var where = new List<string> { "r.form_id = @formId", "r.deleted_at is null", "r.status <> 'draft'", $"{valueSql} is not null" };
        if (values is not null) { args.Add("values", values.ToArray()); where.Add($"{valueSql} = any(@values)"); }
        var ctx = new ConditionContext { UserId = reader?.User?.Id ?? Guid.Empty };
        if (reader?.User is { } u) ctx = (await access.Principals(u.Id, ct)).Context(reader.Ip);
        if (src.Filter is not null && !Condition.IsEmpty(src.Filter))
            where.Add(new ConditionSql(f => hidden.Contains(f) ? null
                    : RecordSecurity.Resolve(schema, f, allowSensitive: canSensitive, guard.SecretCells(f)) is { } field ? (guard.Wrap(f, field.Sql), field.Kind) : null, ctx, args, "sf")
                .Compile(RecordSecurity.NormalizeCondition(src.Filter, schema)));
        if (src.DependsOnTarget is { Length: > 0 } target)
        {
            if (string.IsNullOrWhiteSpace(dependsValue)) return [];
            var targetSql = Text(target, guard);
            if (targetSql is null) return null;
            args.Add("dep", dependsValue);
            where.Add($"core.fa_normalize({targetSql}) = core.fa_normalize(@dep)");
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            args.Add("q", "%" + PersianText.Normalize(q.Trim()) + "%");
            where.Add($"core.fa_normalize(coalesce({labelSql} {AsText}, '') || ' ' || coalesce({valueSql}, '')) like @q");
        }
        // a person only sees options (and labels of given values) of records they may read; saving checks existence only
        if (reader is not null)
            where.Add(await security.Predicate(reader, form, schema, Perm.ViewItems, args, ct));
        // r.id breaks ties: of records sharing a value (and label) the same one is the first every time, so the record a save
        // reads a lookup's fill from (ReadSource) is the record ResolveReferences stores
        var sql = $"""
            select r.id as record_id, {valueSql} as value, {labelSql} as label from forms.records r {RecordSecurity.Join}
            where {string.Join(" and ", where)}
            order by {labelSql} {AsText} nulls last, r.id
            {(limit > 0 ? "limit " + limit : "")}
            """;
        IEnumerable<(Guid RecordId, string Value, JsonNode? Label)> rows = tx is not null
            ? await tx.Connection!.QueryAsync<(Guid, string, JsonNode?)>(tx.Cmd(sql, args, ct))
            : await db.Query<(Guid, string, JsonNode?)>(sql, args, ct);
        // a label the record does not show the reader (an older version's) leaves the value as the label
        return rows.Select(r => new SourceOption(r.Value, labelField is not null && r.Label is not null ? ValueText.Display(labelField, r.Label) : J.Text(r.Label) ?? r.Value, r.RecordId))
            .GroupBy(o => o.Value).Select(g => g.First()).ToList();
    }

    private static async Task SyncFiles(NpgsqlTransaction tx, Guid recordId, ParsedSchema schema, JsonObject data, CancellationToken ct)
    {
        var refs = new List<(string Key, Guid Blob)>();
        foreach (var s in Slots(schema, data).Where(s => FieldTypes.Files.Contains(s.Field.Type)))
        {
            var v = s.Holder[s.Field.Key];
            IEnumerable<JsonObject> items = v is JsonArray a ? a.OfType<JsonObject>() : v is JsonObject o ? [o] : [];
            foreach (var item in items)
                if (Guid.TryParse(J.Str(item, "id"), out var g)) refs.Add((s.ErrorKey == s.Field.Key ? s.Field.Key : $"{s.ErrorKey}.{s.Field.Key}", g));
        }
        await tx.Connection!.ExecuteAsync(tx.Cmd("delete from forms.record_files where record_id = @recordId", new { recordId }, ct));
        if (refs.Count > 0)
            await tx.Connection!.ExecuteAsync(tx.Cmd("""
                insert into forms.record_files (record_id, field_key, blob_id)
                select @recordId, k, b from unnest(@keys::text[], @blobs::uuid[]) as t(k, b) on conflict do nothing
                """, new { recordId, keys = refs.Select(r => r.Key).ToArray(), blobs = refs.Select(r => r.Blob).ToArray() }, ct));
    }

    // ================================================================== API operations

    public async Task<RecordRow?> Find(Guid formId, Guid recordId, bool includeDeleted = false, CancellationToken ct = default) =>
        await db.One<RecordRow>($"select {NamedCols} from forms.records r {NamedJoins} where r.id = @recordId and r.form_id = @formId {(includeDeleted ? "" : "and r.deleted_at is null")}",
            new { formId, recordId }, ct);

    /// <summary>The record if the person may read it (404 otherwise, so existence is not revealed).</summary>
    public async Task<(RecordRow Row, ParsedSchema Schema, JsonObject Raw)> Readable(UserContext who, FormRow form, Guid recordId, bool includeDeleted = false, CancellationToken ct = default)
    {
        var row = await Find(form.Id, recordId, includeDeleted, ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        var current = (await forms.Current(form, ct)).Parsed;
        var perm = row.DeletedAt is null ? Perm.ViewItems : Perm.DeleteItems;
        if (!await security.Can(who, form, current, recordId, perm, ct: ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
        var (raw, schema) = await forms.Version(form.Id, row.FormVersion, ct) ?? throw ApiException.NotFound("نسخهٔ فرم پیدا نشد.");
        return (row, schema, raw);
    }

    public async Task<RecordSaveResult> SaveFromApi(UserContext who, FormRow form, Guid? recordId, RecordInput input, CancellationToken ct = default)
    {
        who.Require();
        var data = input.Data ?? new JsonObject();
        if (recordId is null)
        {
            if (form.CurrentVersion is not { } v) throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
            var status = input.Status ?? "submitted";
            if (status == "draft" && !form.LiveSettings.AllowDraft) throw ApiException.BadRequest("ذخیرهٔ پیش‌نویس در این فرم مجاز نیست.");
            if (status is not ("draft" or "submitted")) throw ApiException.BadRequest("وضعیت باید پیش‌نویس یا ثبت باشد.");
            var created = new FormInquiryRun("save");
            return await FormInquiryRun.Attempts(() =>
                db.Tx((c, tx) => SaveCore(tx, who, form.Id, v, null, data, new RecordSaveOptions(Status: status, Inquiries: created), SaveMode.Write, ct), ct), ct);
        }
        var row = await Find(form.Id, recordId.Value, ct: ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        var next = input.Status ?? row.Status;
        if (next is not ("draft" or "submitted" or "archived")) throw ApiException.BadRequest("وضعیت درست نیست.");
        // a record of an older version is saved under the current one when the page edited it there, or the form's settings say so
        var move = EditMove(form, row, input.FormVersion);
        var run = new FormInquiryRun("save");
        try
        {
            return await FormInquiryRun.Attempts(() =>
                db.Tx((c, tx) => SaveCore(tx, who, form.Id, row.FormVersion, row.Id, data,
                    new RecordSaveOptions(Status: next, ExpectedVersion: input.Version, Inquiries: run), SaveMode.Write, ct, move), ct), ct);
        }
        catch (TransitionRefused e)
        {
            // audited once the transaction rolled back (written in it, the row would go with the change it refuses)
            await e.Audit(audit, who, ct);
            throw;
        }
    }

    /// <summary>The server-side check of data without saving (/validate): the same pipeline as saving, nothing written,
    /// and the data returned as the person may read it (masked, hidden fields removed). Errors are per field.</summary>
    public async Task<(IDictionary<string, string[]> Errors, JsonObject? Data)> Check(UserContext who, FormRow form, Guid? recordId, JsonObject data,
        string? status, CancellationToken ct = default, int? formVersion = null)
    {
        who.Require();
        int version;
        RecordMove? move = null;
        if (recordId is { } rid)
        {
            var (row, _, _) = await Readable(who, form, rid, ct: ct);
            version = row.FormVersion;
            // checked on the version the edit would be saved under (SaveFromApi)
            move = EditMove(form, row, formVersion);
        }
        else version = form.CurrentVersion ?? throw ApiException.BadRequest("این فرم هنوز منتشر نشده است.");
        var run = new FormInquiryRun("validate");
        return await FormInquiryRun.Attempts(async () =>
        {
            await using var c = await db.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            try
            {
                // what the check reads (permissions, settings) runs on this transaction's connection, not a second pooled one
                var r = await db.Within(tx, () => SaveCore(tx, who, form.Id, version, recordId, data,
                    new RecordSaveOptions(Status: status ?? "submitted", Inquiries: run), SaveMode.Check, ct, move));
                return ((IDictionary<string, string[]>)new Dictionary<string, string[]>(), (JsonObject?)r.Data);
            }
            catch (ApiException e) when (e.Errors is not null)
            {
                return (e.Errors, null);
            }
            finally
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
        }, ct);
    }

    /// <summary>Moves a record to the recycle bin; returns its new version. With <paramref name="expectedVersion"/> (a bulk
    /// delete: the version the person saw) a record changed since is refused with 409, as an edit is; a record deleted
    /// meanwhile is not found (never deleted twice).</summary>
    public async Task<int> Delete(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default, int? expectedVersion = null)
    {
        var row = await Find(form.Id, recordId, ct: ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        var current = (await forms.Current(form, ct)).Parsed;
        if (!await security.Can(who, form, current, recordId, Perm.ViewItems, ct: ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
        if (!await security.Can(who, form, current, recordId, Perm.DeleteItems, ct: ct)) throw ApiException.Forbidden("اجازهٔ حذف این رکورد را ندارید.");
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        if (row.ProcessInstanceId is not null && !perms.Has(Perm.ManageLists)) throw ApiException.Forbidden("این رکورد به یک پرونده متصل است و حذف نمی‌شود.");
        if (await security.AboutThem(who, row, ct)) throw StepSubject.Refusal();
        return await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var v = await c.ExecuteScalarAsync<int?>(tx.Cmd("""
                update forms.records set deleted_at = now(), updated_by = @by, updated_at = now(), version = version + 1
                where id = @recordId and deleted_at is null and (@expected::int is null or version = @expected) returning version
                """, new { recordId, by = who.Id, expected = expectedVersion }, ct));
            if (v is null)
            {
                var now = await c.ExecuteScalarAsync<int?>(tx.Cmd("select version from forms.records where id = @recordId and deleted_at is null", new { recordId }, ct))
                          ?? throw ApiException.NotFound("رکورد پیدا نشد.");
                throw new ApiException(409, "version_conflict", "این رکورد را شخص دیگری در این فاصله تغییر داده است؛ صفحه را دوباره بارگذاری کنید.")
                    { Extra = new { version = now } };
            }
            await c.ExecuteAsync(tx.Cmd("insert into forms.record_history (record_id, version, action, changes, changed_by) values (@recordId, @v, 'delete', '{}'::jsonb, @by)",
                new { recordId, v, by = who.Id }, ct));
            await audit.Write(who, "record.deleted", "record", recordId.ToString(), new { form = form.Key, row.Number }, form.WorkspaceId, tx, ct);
            return v.Value;
        }, ct);
    }

    public async Task Restore(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        var row = await Find(form.Id, recordId, includeDeleted: true, ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        if (row.DeletedAt is null) return;
        var current = (await forms.Current(form, ct)).Parsed;
        if (!await security.Can(who, form, current, recordId, Perm.DeleteItems, ct: ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
        // the record of a case an open step of which is about the person is restored by the case's managers (StepSubject)
        if (await security.AboutThem(who, row, ct)) throw StepSubject.Refusal();
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            // a unique value may have been taken while the record was in the recycle bin (deleted records are not compared),
            // and the form's checks may no longer hold for it
            if (row.Status != "draft" && await forms.Version(form.Id, row.FormVersion, ct, tx) is { } version)
            {
                var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
                await CheckUnique(tx, who, form.Id, row, version.Parsed, row.Data, row.Status, errors, ct);
                if (errors.Count > 0) throw ApiException.Validation(errors, "رکورد بازگردانده نشد: مقدار یکتای آن در این فاصله دوباره ثبت شده است.");
                await RunChecks(tx, who, form, row, version.Parsed, current, row.Data, SaveMode.Write, errors, ct);
                if (errors.Count > 0) throw ApiException.Validation(errors, "رکورد بازگردانده نشد: بررسی‌های فرم برای آن برقرار نیست.");
            }
            var v = await c.ExecuteScalarAsync<int>(tx.Cmd("update forms.records set deleted_at = null, updated_by = @by, updated_at = now(), version = version + 1 where id = @recordId returning version",
                new { recordId, by = who.Id }, ct));
            await c.ExecuteAsync(tx.Cmd("insert into forms.record_history (record_id, version, action, changes, changed_by) values (@recordId, @v, 'restore', '{}'::jsonb, @by)",
                new { recordId, v, by = who.Id }, ct));
            await audit.Write(who, "record.restored", "record", recordId.ToString(), new { form = form.Key, row.Number }, form.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>The record page: data as this person may see it, the schema of its version and what they may do.</summary>
    public async Task<JsonObject> View(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        var (row, schema, raw) = await Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        var canSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        var fieldAccess = await security.FieldAccess(who, schema, current, ct);
        var masked = new List<string>();
        var data = RecordSecurity.ForReader(row.Data, schema, current, canSensitive, fieldAccess, masked);
        var deleted = row.DeletedAt is not null;
        // a record of an archived workspace is read-only until the workspace is restored (FormStore.RequireWritable)
        var frozen = form.WorkspaceArchivedAt is not null;
        var manage = perms.Has(Perm.ManageLists);
        // the record of a case an open step of which is about the person: its managers change it, restore it and its
        // permissions (StepSubject) — asked only when the person could do any of that (a reader is told nothing about the
        // case's steps, and no question is asked for them)
        var about = row.ProcessInstanceId is not null
                    && (deleted || manage || perms.Has(Perm.ShareItems) || perms.Has(Perm.ManagePermissions))
                    && await security.AboutThem(who, row, ct);
        // EditItems on this record, and on a process case's record ManageLists as well (edited from the kartable)
        var canEdit = !frozen && await security.CanEdit(who, form, current, row, ct: ct, about: about);
        var canDelete = !frozen && !deleted && await security.Can(who, form, current, recordId, Perm.DeleteItems, ct: ct)
                        && (row.ProcessInstanceId is null || manage && !about);
        var mine = who.User is { } u && row.OwnerId == u.Id;
        var staff = await security.CanReadInternal(who, form, current, recordId, ct: ct);
        // Comment on this record (its row filters applied), or owning it
        var comment = !frozen && !deleted && await security.CanComment(who, form, current, row, ct: ct);
        var attach = !frozen && await MayAttach(who, form, current, row, ct);
        // a transition is taken with the board's patch, which keeps to the open step of the record's case (RecordPatch)
        var step = canEdit && current.Workflow is not null && row.ProcessInstanceId is { } instance && caseSteps.FirstOrDefault() is { } steps
            ? await steps.OpenFieldStates(instance, form.Id, ct) : null;
        return new JsonObject
        {
            ["record"] = RecordJson(row, data),
            ["form"] = new JsonObject
            {
                ["id"] = form.Id, ["key"] = form.Key, ["title"] = form.Title, ["kind"] = form.Kind, ["securableId"] = form.SecurableId,
                ["currentVersion"] = form.CurrentVersion, ["archived"] = frozen,
            },
            // the workflow's who, conditions and actions are its designers' (WorkflowDef.ForReaders)
            ["schema"] = manage ? raw.DeepClone() : WorkflowDef.ForReaders(raw).DeepClone(),
            ["masked"] = new JsonArray(masked.Select(m => (JsonNode?)m).ToArray()),
            ["fieldAccess"] = StatesJson(fieldAccess),
            // a record of an older version: its versions, and whether it moves (RecordStore.Upgrade) or moves on an edit
            ["upgrade"] = await UpgradeInfo(who, form, row, schema, canEdit, ct),
            // the form's workflow: statuses, the record's status and the transitions this person may take now
            ["workflow"] = await RecordWorkflow.Describe(db, access, who, current, schema, row, canEdit, fieldAccess, step, validator, ct),
            // why the person changes neither the record nor its permissions while a step of its case about them is open (to
            // one who would: a reader is told nothing about the case's steps)
            ["managedByOthers"] = about && (manage || perms.Has(Perm.ShareItems) || perms.Has(Perm.ManagePermissions)) ? StepSubject.ManagedByOthers : null,
            ["permissions"] = new JsonObject
            {
                ["edit"] = canEdit,
                ["delete"] = canDelete,
                ["restore"] = !frozen && deleted && !about && await security.Can(who, form, current, recordId, Perm.DeleteItems, ct: ct),
                ["comment"] = comment,
                // reads (and, with comment, writes) internal comments: reads the record through its permissions
                ["internalComments"] = staff,
                // attaches files to the record (its «پیوست‌ها» tab): what a comment needs, or editing it (edit above)
                ["attach"] = attach,
                ["history"] = perms.Has(Perm.ViewVersions) || mine,
                ["share"] = !about && (perms.Has(Perm.ShareItems) || perms.Has(Perm.ManagePermissions)),
                ["managePermissions"] = !about && perms.Has(Perm.ManagePermissions),
                ["export"] = perms.Has(Perm.ExportData),
                ["viewSensitive"] = canSensitive,
                ["design"] = manage,
            },
        };
    }

    public static JsonObject StatesJson(IReadOnlyDictionary<string, string> states)
    {
        var o = new JsonObject();
        foreach (var (k, v) in states) o[k] = v;
        return o;
    }

    public static JsonObject RecordJson(RecordRow r, JsonObject data) => new()
    {
        ["id"] = r.Id,
        ["formId"] = r.FormId,
        ["formVersion"] = r.FormVersion,
        ["number"] = r.Number,
        ["title"] = r.Title,
        ["status"] = r.Status,
        ["version"] = r.Version,
        ["data"] = data,
        ["ownerId"] = r.OwnerId,
        ["ownerName"] = r.OwnerName,
        ["createdBy"] = r.CreatedBy,
        ["createdByName"] = r.CreatedByName,
        ["createdAt"] = r.CreatedAt,
        ["updatedBy"] = r.UpdatedBy,
        ["updatedByName"] = r.UpdatedByName,
        ["updatedAt"] = r.UpdatedAt,
        ["submittedAt"] = r.SubmittedAt,
        ["resolvedAt"] = r.ResolvedAt,
        ["deletedAt"] = r.DeletedAt,
        ["processInstanceId"] = r.ProcessInstanceId,
        ["securableId"] = r.SecurableId,
        ["uniquePermissions"] = r.UniquePermissions,
    };

    /// <summary>Per-field history (from → to), masked and trimmed like the record itself.</summary>
    public async Task<List<JsonObject>> History(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        var (row, schema, _) = await Readable(who, form, recordId, includeDeleted: true, ct);
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        if (!perms.Has(Perm.ViewVersions) && row.OwnerId != who.User?.Id) throw ApiException.Forbidden("اجازهٔ دیدن تاریخچه را ندارید.");
        var current = (await forms.Current(form, ct)).Parsed;
        var canSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        var fieldAccess = await security.FieldAccess(who, schema, current, ct);
        var items = await db.Rows("""
            select h.id, h.version, h.action, h.changes, h.changed_by, u.display_name as changed_by_name, h.changed_at
            from forms.record_history h left join iam.users u on u.id = h.changed_by
            where h.record_id = @recordId order by h.id desc limit 500
            """, new { recordId }, ct);
        // a record moved from older versions: their rows are read by those versions' rules too
        var rules = await HistoryReader(who, form, row, schema, current, fieldAccess, items, ct);
        foreach (var h in items)
        {
            if (h["changes"] is not JsonObject changes) continue;
            var from = new JsonObject();
            var to = new JsonObject();
            foreach (var (k, v) in changes) { from[k] = v?["from"]?.DeepClone(); to[k] = v?["to"]?.DeepClone(); }
            var mf = new List<string>();
            var mt = new List<string>();
            var safeFrom = rules.ForReader(from, canSensitive, mf);
            var safeTo = rules.ForReader(to, canSensitive, mt);
            var result = new JsonObject();
            foreach (var (k, _) in changes)
            {
                if (rules.Hidden(k)) continue;
                var f = rules.Field(k);
                result[k] = new JsonObject
                {
                    ["label"] = k switch
                    {
                        "$status" => "وضعیت",
                        AttachmentsKey => AttachmentsLabel,
                        VersionKey => VersionLabel,
                        _ => f?.Label ?? (SystemFields.ByKey.TryGetValue(k, out var sys) ? sys.Label : k),
                    },
                    // attaching and removing files: their names, as a file field's value reads
                    ["type"] = k switch
                    {
                        "$status" => "status",
                        AttachmentsKey => "files",
                        VersionKey => "formVersion",
                        _ => f?.Type ?? (SystemFields.ByKey.TryGetValue(k, out var st) ? st.Type : null),
                    },
                    ["from"] = safeFrom[k]?.DeepClone(),
                    ["to"] = safeTo[k]?.DeepClone(),
                    ["masked"] = mf.Contains(k) || mt.Contains(k),
                };
            }
            h["changes"] = result;
        }
        return items;
    }

    // ------------------------------------------------------------------ comments

    public const int MaxCommentLength = 4000;

    /// <summary>
    /// The comments of a record the person may read: every public one, and the internal ones only to people who read the
    /// record through its permissions (<see cref="RecordSecurity.InternalPredicate"/>) — someone who only submitted it
    /// never sees them. Each with the people it named (mentions), the groups and units it named, whether its text was
    /// changed (edits: the earlier texts its history holds), for its author while the edit window is open until when it
    /// may still be changed (editableUntil), and the files it carries (attachments: id, blobId — the file at
    /// /api/files/{blobId} —, name, size, contentType).
    /// </summary>
    public async Task<List<JsonObject>> Comments(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        await Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var staff = await security.CanReadInternal(who, form, current, recordId, ct: ct);
        var minutes = (await settings.Get<FormsSettings>(ct)).CommentEditMinutes;
        // mentions: the people a comment named (Collaboration checked each one could read it); the members of a group it
        // named were notified as well, but only the group is shown
        return await db.Rows("""
            select c.id, c.author_id, u.display_name as author_name, c.body, c.created_at, (c.author_id = @me) as mine, c.visibility, c.edited_at,
                   (select count(*) from forms.comment_edits e where e.comment_id = c.id)::int as edits,
                   case when c.author_id = @me and @minutes > 0 and now() < c.created_at + make_interval(mins => @minutes)
                        then c.created_at + make_interval(mins => @minutes) end as editable_until,
                   coalesce((select jsonb_agg(jsonb_build_object('userId', m.user_id, 'username', mu.username::text, 'name', mu.display_name) order by mu.display_name)
                             from forms.comment_mentions m join iam.users mu on mu.id = m.user_id where m.comment_id = c.id and m.direct), '[]'::jsonb) as mentions,
                   coalesce((select jsonb_agg(jsonb_build_object('type', g.principal_type, 'id', g.principal_id, 'name', g.name) order by g.name)
                             from forms.comment_group_mentions g where g.comment_id = c.id), '[]'::jsonb) as group_mentions,
                   coalesce((select jsonb_agg(jsonb_build_object('id', a.id, 'blobId', a.blob_id, 'name', b.file_name, 'size', b.size, 'contentType', b.content_type)
                                              order by a.added_at, a.id)
                             from forms.record_attachments a join core.blobs b on b.id = a.blob_id
                             where a.comment_id = c.id and a.removed_at is null), '[]'::jsonb) as attachments
            from forms.record_comments c left join iam.users u on u.id = c.author_id
            where c.record_id = @recordId and c.deleted_at is null and (@staff or c.visibility = 'public')
            order by c.created_at, c.id
            """, new { recordId, me = who.Id, staff, minutes }, ct);
    }

    /// <summary>Runs inside the transaction that writes a comment or changes its text, after its row (Collaboration:
    /// mentions, watchers); it may refuse the comment by throwing.</summary>
    public delegate Task CommentHook(NpgsqlTransaction tx, CommentWrite write);

    private static ApiException Invalid(string key, string message) => ApiException.Validation(new Dictionary<string, string[]> { [key] = [message] });

    /// <summary>The trimmed text of a comment: empty only for one that carries files.</summary>
    private static string CommentBody(string? body, bool withFiles = false)
    {
        body = (body ?? "").Trim();
        if (body.Length == 0 && !withFiles) throw Invalid("body", "متن نظر خالی است.");
        if (body.Length > MaxCommentLength) throw Invalid("body", "نظر حداکثر ۴۰۰۰ نویسه است.");
        return body;
    }

    /// <summary>Commenting on the record: owning it, or Comment on this record — the row filters of the assignments that
    /// grant it applied (<see cref="RecordSecurity.CanComment"/>).</summary>
    private async Task DemandComment(UserContext who, FormRow form, ParsedSchema current, RecordRow row, CancellationToken ct)
    {
        if (!await security.CanComment(who, form, current, row, ct: ct)) throw ApiException.Forbidden("اجازهٔ نوشتن نظر را ندارید.");
    }

    private const string InternalOnly = "نظر داخلی را کسانی می‌نویسند که این رکورد را با دسترسی خود می‌بینند، نه فقط به‌عنوان ثبت‌کنندهٔ آن.";

    /// <summary>
    /// Writes a comment on a record the person may comment on (Comment, or owning it); an internal one also needs reading
    /// the record through its permissions (<see cref="RecordSecurity.CanReadInternal"/>). A comment's visibility never
    /// changes afterwards. The files it carries (at most <see cref="MaxFilesPerAttach"/>, the writer's own uploads checked
    /// by <see cref="BlobStore.Attachable"/>) are part of it: read by its readers, gone when it is deleted.
    /// </summary>
    public async Task<Guid> AddComment(UserContext who, FormRow form, Guid recordId, CommentInput input, CancellationToken ct = default, CommentHook? hook = null)
    {
        var me = who.Require().Id;
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        await DemandComment(who, form, current, row, ct);
        var @internal = input.Visibility switch
        {
            null or "" or "public" => false,
            "internal" => true,
            _ => throw Invalid("visibility", "نظر باید «عمومی» یا «داخلی» باشد."),
        };
        if (@internal && !await security.CanReadInternal(who, form, current, recordId, ct: ct)) throw ApiException.Forbidden(InternalOnly);
        var fileIds = FileIds(input.Attachments, "attachments", required: false);
        var body = CommentBody(input.Body, withFiles: fileIds.Count > 0);
        var files = await blobStore.Attachable(fileIds, me, ct);
        var id = Uuid7.New();
        var visibility = @internal ? "internal" : "public";
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            await c.ExecuteAsync(tx.Cmd("insert into forms.record_comments (id, record_id, author_id, body, visibility) values (@id, @recordId, @by, @body, @visibility)",
                new { id, recordId, by = who.Id, body, visibility }, ct));
            var added = files.Count == 0 ? new List<BlobInfo>() : (await AddAttachments(tx, recordId, id, files, me, ct)).Added;
            await audit.Write(who, "record.commented", "record", recordId.ToString(),
                new { form = form.Key, row.Number, comment = id, visibility, files = added.Select(f => f.FileName).ToArray() }, form.WorkspaceId, tx, ct);
            // mentions and watchers (Collaboration): the owner watches the record and hears of comments with its other watchers
            if (hook is not null) await hook(tx, new CommentWrite(row, id, body, @internal, input.Mentions ?? [], Edit: false));
        }, ct);
        return id;
    }

    private sealed class CommentState
    {
        public Guid AuthorId { get; set; }
        public string Body { get; set; } = "";
        public string Visibility { get; set; } = "public";
        public DateTime CreatedAt { get; set; }
        public DateTime? EditedAt { get; set; }
        public bool Open { get; set; }
    }

    /// <summary>
    /// Changes the text of a comment: only its author, while they may still comment on the record (and, for an internal
    /// one, read it through its permissions), and only within <see cref="FormsSettings.CommentEditMinutes"/> of writing it
    /// — the database's clock decides, which stamped it. The text it replaces is kept for the comment's readers
    /// (<see cref="CommentEdits"/>); an unchanged text changes nothing. An internal comment is «not found» for people who
    /// may not read it. The files it carries stay as they are (a comment with files may have no text).
    /// </summary>
    public async Task EditComment(UserContext who, FormRow form, Guid recordId, Guid commentId, CommentEditInput input, CancellationToken ct = default,
        CommentHook? hook = null)
    {
        var me = who.Require().Id;
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var staff = await security.CanReadInternal(who, form, current, recordId, ct: ct);
        var minutes = (await settings.Get<FormsSettings>(ct)).CommentEditMinutes;
        var found = await db.One<(Guid AuthorId, string Visibility)>(
            "select author_id, visibility from forms.record_comments where id = @commentId and record_id = @recordId and deleted_at is null", new { commentId, recordId }, ct);
        if (found.AuthorId == Guid.Empty || (found.Visibility == "internal" && !staff && found.AuthorId != me)) throw ApiException.NotFound("نظر پیدا نشد.");
        if (found.AuthorId != me) throw ApiException.Forbidden("فقط نویسندهٔ نظر می‌تواند آن را ویرایش کند.");
        await DemandComment(who, form, current, row, ct);
        if (found.Visibility == "internal" && !staff) throw ApiException.Forbidden(InternalOnly);
        if (minutes <= 0) throw ApiException.Forbidden("ویرایش نظرها در این سامانه بسته است.");
        var withFiles = await db.Scalar<bool>("select exists(select 1 from forms.record_attachments where comment_id = @commentId and removed_at is null)",
            new { commentId }, ct);
        var body = CommentBody(input.Body, withFiles);
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var cm = await c.QueryFirstOrDefaultAsync<CommentState>(tx.Cmd("""
                select author_id, body, visibility, created_at, edited_at, (now() < created_at + make_interval(mins => @minutes)) as open
                from forms.record_comments where id = @commentId and record_id = @recordId and deleted_at is null
                for update
                """, new { commentId, recordId, minutes }, ct)) ?? throw ApiException.NotFound("نظر پیدا نشد.");
            if (!cm.Open) throw ApiException.Forbidden($"مهلت ویرایش این نظر ({FormValidator.FaNum(minutes)} دقیقه پس از نوشتن آن) گذشته است.");
            if (cm.Body == body) return;
            await c.ExecuteAsync(tx.Cmd("insert into forms.comment_edits (comment_id, body, written_at, replaced_by) values (@commentId, @old, @written, @me)",
                new { commentId, old = cm.Body, written = cm.EditedAt ?? cm.CreatedAt, me }, ct));
            await c.ExecuteAsync(tx.Cmd("update forms.record_comments set body = @body, edited_at = now() where id = @commentId", new { commentId, body }, ct));
            await audit.Write(who, "record.comment_edited", "record", recordId.ToString(), new { form = form.Key, row.Number, comment = commentId }, form.WorkspaceId, tx, ct);
            if (hook is not null) await hook(tx, new CommentWrite(row, commentId, body, cm.Visibility == "internal", input.Mentions ?? [], Edit: true));
        }, ct);
    }

    /// <summary>The texts a comment's edits replaced, newest first (each as it read from writtenAt until replacedAt), for
    /// whoever may read the comment.</summary>
    public async Task<List<JsonObject>> CommentEdits(UserContext who, FormRow form, Guid recordId, Guid commentId, CancellationToken ct = default)
    {
        await Readable(who, form, recordId, includeDeleted: true, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        var visibility = await db.Scalar<string?>("select visibility from forms.record_comments where id = @commentId and record_id = @recordId and deleted_at is null",
            new { commentId, recordId }, ct);
        if (visibility is null || (visibility == "internal" && !await security.CanReadInternal(who, form, current, recordId, ct: ct)))
            throw ApiException.NotFound("نظر پیدا نشد.");
        return await db.Rows("""
            select e.id, e.body, e.written_at, e.replaced_at, u.display_name as replaced_by_name
            from forms.comment_edits e left join iam.users u on u.id = e.replaced_by
            where e.comment_id = @commentId order by e.id desc
            """, new { commentId }, ct);
    }

    /// <summary>Deletes a comment (its author, or ManageLists on the record — never the person an open step of the record's
    /// case is about, while it is open) with the files it carries: they are no longer listed nor served (removed by the
    /// deleter, kept for the audit).</summary>
    public async Task DeleteComment(UserContext who, FormRow form, Guid recordId, Guid commentId, CancellationToken ct = default)
    {
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        var (author, visibility) = await db.One<(Guid AuthorId, string Visibility)>(
            "select author_id, visibility from forms.record_comments where id = @commentId and record_id = @recordId and deleted_at is null", new { commentId, recordId }, ct);
        var current = (await forms.Current(form, ct)).Parsed;
        if (author == Guid.Empty
            || (visibility == "internal" && author != who.User?.Id && !await security.CanReadInternal(who, form, current, recordId, ct: ct)))
            throw ApiException.NotFound("نظر پیدا نشد.");
        var perms = await security.RecordPerms(who, form, row.SecurableId, ct);
        if (author != who.User?.Id && !perms.Has(Perm.ManageLists)) throw ApiException.Forbidden("فقط نویسندهٔ نظر می‌تواند آن را حذف کند.");
        // someone else's comment on the record of a case an open step of which is about the person: its managers moderate it (StepSubject)
        if (author != who.User?.Id && await security.AboutThem(who, row, ct)) throw StepSubject.Refusal();
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            await c.ExecuteAsync(tx.Cmd("update forms.record_comments set deleted_at = now() where id = @commentId", new { commentId }, ct));
            var files = await c.ExecuteAsync(tx.Cmd("update forms.record_attachments set removed_at = now(), removed_by = @me where comment_id = @commentId and removed_at is null",
                new { commentId, me = who.Id }, ct));
            await audit.Write(who, "record.comment_deleted", "record", recordId.ToString(), new { comment = commentId, files }, form.WorkspaceId, tx, ct);
        }, ct);
    }

    // ------------------------------------------------------------------ item-level permissions

    /// <summary>Gives the record a securable (inheriting from the form) so it can get unique permissions in PermissionsPanel.</summary>
    public async Task<Guid> EnsureSecurable(UserContext who, FormRow form, Guid recordId, CancellationToken ct = default)
    {
        var (row, _, _) = await Readable(who, form, recordId, ct: ct);
        if (row.SecurableId is { } existing) return existing;
        var perms = await access.Effective(who, form.SecurableId, ct);
        if (!perms.Has(Perm.ManagePermissions) && !perms.Has(Perm.ShareItems)) throw ApiException.Forbidden("اجازهٔ تعیین دسترسی این رکورد را ندارید.");
        Guid sid = Guid.Empty;
        await db.Tx(async (c, tx) =>
        {
            var current = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select securable_id from forms.records where id = @recordId for update", new { recordId }, ct));
            if (current is { } cur) { sid = cur; return; }
            sid = await securables.Create(tx, "record", form.SecurableId, row.Title ?? row.Number ?? form.Title, row.OwnerId, form.WorkspaceId, ct: ct);
            await c.ExecuteAsync(tx.Cmd("update forms.records set securable_id = @sid where id = @recordId", new { sid, recordId }, ct));
            await audit.Write(who, "record.securable_created", "record", recordId.ToString(), new { form = form.Key, row.Number, securable = sid }, form.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return sid;
    }
}
