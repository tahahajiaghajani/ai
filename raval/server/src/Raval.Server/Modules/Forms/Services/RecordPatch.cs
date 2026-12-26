using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>PATCH body: the values to change (field keys, or $status / $owner) and the record version the person saw.</summary>
public sealed record RecordPatchInput(JsonObject? Set, int? ExpectedVersion);

/// <summary>
/// A few values of a record changed from a board, calendar or timeline (a card moved to another column, a bar dragged):
/// <c>PATCH /api/forms/{id}/records/{rid} { set: { field: value, … }, expectedVersion }</c> (docs/spec/WORK.md §A).
/// <list type="bullet">
/// <item>The record goes through the module's own save path (<see cref="RecordStore.Save"/>) with the new values, so it is
/// validated whole — server rules, requiredIf, unique, calc recomputed — and gets history, audit, numbering and optimistic
/// concurrency (409 with the current version) as any edit does; $status moves through the save's status transitions.</item>
/// <item>Where a full edit quietly keeps the values a person may not change, a move that cannot happen is refused with a
/// Persian message: a system field, a field hidden or read-only for the person (field access), a field the open step of
/// the record's process case makes hidden or read-only (its field states), a field the form's own rules keep read-only or
/// hidden in the record's new state. Edit permission is the records page's own rule, case records included. The open
/// step's states also take part in the save, as the kartable's saves: a field it requires cannot be emptied.</item>
/// <item>The owner ($owner, on its own) changes with list design rights on the record, as automation's setOwner.</item>
/// <item>The values a workflow transition's screen filled go with its status (docs/spec/WORK.md §G): files — those the
/// person uploaded — and tables too, which the save takes as a full edit does.</item>
/// </list>
/// Nothing in the answer depends on whether a value the person may not read (sensitive, without ViewSensitive) equals the
/// stored one: such a write always makes a new version, and whether a field is locked is decided by the form's rules on the
/// values asked for, never by comparing them with the stored ones.
/// The answer is the record as the person may now read it (masked, hidden fields removed), or <c>readable: false</c> when
/// the change took it out of the records they may read.
/// </summary>
public sealed class RecordPatch(Db db, FormStore forms, RecordStore records, RecordSecurity security, FormValidator validator, AuditService audit,
    IEnumerable<ICaseSteps> caseSteps, AccessService access)
{
    private const string Conflict = "این رکورد را شخص دیگری در این فاصله تغییر داده است؛ صفحه را دوباره بارگذاری کنید.";

    public async Task<JsonObject> Apply(UserContext who, FormRow form, Guid recordId, RecordPatchInput input, CancellationToken ct = default)
    {
        who.Require();
        var set = input.Set;
        if (set is null || set.Count == 0) throw ApiException.BadRequest("تغییری فرستاده نشده است.");
        if (set.Count > 50) throw ApiException.BadRequest("در یک تغییر حداکثر ۵۰ فیلد عوض می‌شود.");
        if (input.ExpectedVersion is not { } expected) throw ApiException.BadRequest("نسخهٔ رکوردی که دیده‌اید (expectedVersion) لازم است.");
        // 404 for a record the person may not read (its existence is not revealed), 403 when they may read but not edit it
        var (row, schema, _) = await records.Readable(who, form, recordId, ct: ct);
        var current = (await forms.Current(form, ct)).Parsed;
        if (!await security.Can(who, form, current, recordId, Perm.EditItems, ct: ct)) throw ApiException.Forbidden("اجازهٔ ویرایش این رکورد را ندارید.");
        // the save and the owner change ask again inside their transactions
        await forms.RequireWritable(form);

        if (set.ContainsKey("$owner"))
        {
            if (set.Count > 1) throw ApiException.BadRequest("مالک رکورد جدا از فیلدهای دیگر تغییر می‌کند.");
            return await ChangeOwner(who, form, row, current, set["$owner"], expected, ct);
        }

        var fieldAccess = await security.FieldAccess(who, schema, current, ct);
        // the open step of the record's case decides what may change, as in the kartable
        IReadOnlyDictionary<string, string>? step = null;
        if (row.ProcessInstanceId is { } instance && caseSteps.FirstOrDefault() is { } steps)
            step = await steps.OpenFieldStates(instance, form.Id, ct);

        var data = new JsonObject();
        string? status = null;
        var fields = new List<FieldDef>();
        foreach (var (key, value) in set)
        {
            if (key == "$status")
            {
                status = J.Text(value);
                if (status is null || !SystemFields.StatusLabels.ContainsKey(status)) throw Invalid(key, "وضعیت درست نیست.");
                continue;
            }
            if (SystemFields.ByKey.TryGetValue(key, out var system)) throw ApiException.BadRequest($"«{system.Label}» را سامانه پر می‌کند و تغییر نمی‌کند.");
            var f = schema.Field(key) ?? throw ApiException.BadRequest($"فیلد «{key}» در این فرم نیست.");
            if (FieldTypes.Computed.Contains(f.Type) || f.Type == "hidden") throw ApiException.BadRequest($"«{f.Label}» خودکار پر می‌شود و تغییر نمی‌کند.");
            // files and tables come from a workflow transition's screen: the save takes them as a full edit does (files the
            // person uploaded, a table's hidden and masked cells kept)
            if (fieldAccess.GetValueOrDefault(key) is "hidden" or "readonly") throw ApiException.Forbidden($"«{f.Label}» برای شما قابل ویرایش نیست.");
            if (step?.GetValueOrDefault(key) is "hidden" or "readonly") throw ApiException.Forbidden($"«{f.Label}» در مرحلهٔ جاری پروندهٔ این رکورد قابل تغییر نیست.");
            if (RecordSecurity.LooksMasked(value)) throw Invalid(key, $"«{f.Label}» را دوباره وارد کنید.");
            data[key] = value?.DeepClone();
            fields.Add(f);
        }

        // a stale card learns it is stale before anything else is decided on data it has not seen (the save checks again)
        if (row.Version != expected) throw new ApiException(409, "version_conflict", Conflict) { Extra = new { version = row.Version } };
        var nextStatus = status ?? row.Status;
        var states = RecordSecurity.MergeStates(step, fieldAccess);
        // the form's own rules may keep a field read-only or hidden in the record's new state: such a move is refused, not
        // ignored. Decided by the rules on the new state — the stored data with the values asked for, as the save decides
        // first — for every field asked for, also when its value is the stored one: comparing values would tell a person who
        // may not read a sensitive value whether their value equals it (a locked field keeps it either way)
        var asked = FormValidator.Clone(row.Data);
        foreach (var f in fields) asked[f.Key] = ValueNormalizer.Normalize(f, data[f.Key]);
        // the rules read the person and the day as the save reads them (ExprContext)
        var context = FormValidator.NeedsPerson(schema) ? await db.Use(c => ExprContext.Load(c, null, who, ct), ct) : ExprContext.Anonymous();
        var scope = FormValidator.Scope(schema, validator.ApplyCalcs(schema, asked, context), context);
        RefuseLocked(fields.Where(f => !validator.Mode(schema.ByKey[f.Key], scope, states).Editable).ToList());

        // the values asked for that the person may not read (sensitive, without ViewSensitive on the record)
        var sensitive = fields.Where(f => f.Sensitive || current.Field(f.Key)?.Sensitive == true).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var blind = sensitive.Count > 0 && !who.IsSystem && !(await security.RecordPerms(who, form, row.SecurableId, ct)).Has(Perm.ViewSensitive)
            ? sensitive : [];
        // such a value is always written, as a full edit writes it: whether it equals the stored one must not show (a move
        // that changes nothing keeps the version)
        if (blind.Count == 0 && nextStatus == row.Status && fields.All(f => Same(f, asked[f.Key], row.Data[f.Key])))
            return await Answer(who, form, recordId, current, ct);     // nothing changes: no new version, no history
        // the external inquiries the change needs (a field one sends changed) are made outside the transaction, as a full
        // edit makes them, and refuse it with the inquiry's message
        var inquiries = new FormInquiryRun("save");
        try
        {
            await FormInquiryRun.Attempts(() => db.Tx(async (c, tx) =>
            {
                var saved = await records.Save(tx, who, form.Id, row.FormVersion, row.Id, data,
                    new RecordSaveOptions(FieldStates: step, Status: nextStatus, ExpectedVersion: expected, Inquiries: inquiries), ct);
                // the save decides with the same rules and states, so it keeps nothing asked for; should it still keep a value the
                // person reads, the move is refused rather than half done (values they may not read are never compared). A
                // table's rows are merged by the save — cells hidden from the person or masked keep their stored values, row
                // calculations are recomputed — so they are not compared: whether it may change was decided above
                RefuseLocked(fields.Where(f => !blind.Contains(f.Key) && f.Type != "grid" && !Same(f, asked[f.Key], saved.Data[f.Key])).ToList());
                return true;
            }, ct), ct);
        }
        catch (TransitionRefused e)
        {
            // a workflow transition refused to the person (a board's move, a bulk change): audited once the transaction rolled back
            await e.Audit(audit, who, ct);
            throw;
        }
        return await Answer(who, form, recordId, current, ct);
    }

    private static void RefuseLocked(List<FieldDef> locked)
    {
        if (locked.Count == 0) return;
        throw ApiException.Validation(locked.ToDictionary(f => f.Key, f => new[] { $"«{f.Label}» در این وضعیت رکورد قابل ویرایش نیست." }),
            locked.Count == 1 ? $"«{locked[0].Label}» در این وضعیت رکورد قابل ویرایش نیست." : "این فیلدها در این وضعیت رکورد قابل ویرایش نیستند.");
    }

    private static ApiException Invalid(string key, string message) =>
        ApiException.Validation(new Dictionary<string, string[]> { [key] = [message] }, message);

    /// <summary>Whether a stored value is the value that was asked for (people, groups, units, lookups and files by id;
    /// numbers by value).</summary>
    public static bool Same(FieldDef f, JsonNode? asked, JsonNode? stored)
    {
        if (FormValidator.Empty(asked) && FormValidator.Empty(stored)) return true;
        if (FormValidator.Empty(asked) || FormValidator.Empty(stored)) return false;
        if (f.Type == "lookup" && f.Multiple) return RecordStore.KeyTexts(f, asked).SequenceEqual(RecordStore.KeyTexts(f, stored));
        if (f.Type is "user" or "group" or "orgUnit" or "lookup") return RecordStore.KeyText(f, asked) == RecordStore.KeyText(f, stored);
        static string? Id(JsonNode? x) => x is JsonObject o ? J.Str(o, "id") : J.Text(x);
        if (f.Type == "users" && asked is JsonArray a && stored is JsonArray s) return a.Select(Id).SequenceEqual(s.Select(Id));
        // the save gives a file its name, size and type
        if (f.Type is "file" or "image" or "signature") return Id(asked) == Id(stored);
        if (f.Type == "files" && asked is JsonArray fa && stored is JsonArray fs) return fa.Select(Id).SequenceEqual(fs.Select(Id));
        if (FieldTypes.Numeric.Contains(f.Type)) return J.Num(asked) is { } x && J.Num(stored) is { } y && x == y;
        return JsonNode.DeepEquals(asked, stored);
    }

    /// <summary>The answer: the record as the person may read it now, and whether they may still edit it.</summary>
    private async Task<JsonObject> Answer(UserContext who, FormRow form, Guid recordId, ParsedSchema current, CancellationToken ct)
    {
        var row = await records.Find(form.Id, recordId, ct: ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
        if (!await security.Can(who, form, current, recordId, Perm.ViewItems, ct: ct))
            return new JsonObject { ["id"] = recordId, ["readable"] = false };
        var schema = (await forms.Version(form.Id, row.FormVersion, ct))?.Parsed ?? current;
        var perms = who.IsSystem ? Perms.All : await security.RecordPerms(who, form, row.SecurableId, ct);
        var canSensitive = who.IsSystem || perms.Has(Perm.ViewSensitive);
        var masked = new List<string>();
        var data = RecordSecurity.ForReader(row.Data, schema, current, canSensitive, await security.FieldAccess(who, schema, current, ct), masked);
        var item = RecordStore.RecordJson(row, data);
        item["masked"] = new JsonArray(masked.Select(m => (JsonNode?)m).ToArray());
        var editable = form.WorkspaceArchivedAt is null && await security.Can(who, form, current, recordId, Perm.EditItems, ct: ct)
                       && (row.ProcessInstanceId is null || perms.Has(Perm.ManageLists) && !await security.AboutThem(who, row, ct));
        item["editable"] = editable;
        // the workflow's transitions the person may take from the record's new status (the card's next moves), decided as
        // the next patch will be: with the open step of the record's case
        if (current.Workflow is not null)
        {
            var flow = editable ? await RecordWorkflow.Evaluator.For(db, access, who, current, ct) : null;
            JsonArray moves = [];
            if (flow is not null)
            {
                await flow.Prepare([row], ct);
                var step = row.ProcessInstanceId is { } instance && caseSteps.FirstOrDefault() is { } steps ? await steps.OpenFieldStates(instance, form.Id, ct) : null;
                moves = flow.Offered(row, schema, await security.FieldAccess(who, schema, current, ct), step, validator);
            }
            item["transitions"] = moves;
        }
        return new JsonObject { ["id"] = recordId, ["readable"] = true, ["version"] = row.Version, ["record"] = item };
    }

    /// <summary>A new owner (an active user) for the record: list design rights on it, the version the person saw, history and audit.</summary>
    private async Task<JsonObject> ChangeOwner(UserContext who, FormRow form, RecordRow row, ParsedSchema current, JsonNode? value, int expected, CancellationToken ct)
    {
        var perms = who.IsSystem ? Perms.All : await security.RecordPerms(who, form, row.SecurableId, ct);
        if (!perms.Has(Perm.ManageLists)) throw ApiException.Forbidden("تغییر مالک رکورد دسترسی طراحی فهرست می‌خواهد.");
        // the record of a case an open step of which is about the person changes hands by the case's managers (StepSubject)
        if (await security.AboutThem(who, row, ct)) throw StepSubject.Refusal();
        Guid? owner = value is JsonObject o ? (Guid.TryParse(J.Str(o, "id"), out var g) ? g : null) : Guid.TryParse(J.Text(value), out var g2) ? g2 : null;
        if (owner is null) throw Invalid("$owner", "مالک تازه را انتخاب کنید؛ رکورد بی‌مالک نمی‌ماند.");
        await db.Tx(async (c, tx) =>
        {
            await forms.RequireWritable(form, tx, ct);
            var locked = await c.QueryFirstOrDefaultAsync<OwnerRow>(tx.Cmd(
                "select r.version, r.owner_id, u.display_name as owner_name from forms.records r left join iam.users u on u.id = r.owner_id where r.id = @id and r.deleted_at is null for update of r",
                new { id = row.Id }, ct)) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
            if (locked.Version != expected) throw new ApiException(409, "version_conflict", Conflict) { Extra = new { version = locked.Version } };
            if (locked.OwnerId == owner) return;
            var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("select display_name from iam.users where id = @owner and status = 'active' and deleted_at is null",
                new { owner }, ct)) ?? throw Invalid("$owner", "کاربری که مالک می‌شود پیدا نشد یا فعال نیست.");
            var version = await c.ExecuteScalarAsync<int>(tx.Cmd("""
                update forms.records set owner_id = @owner, updated_by = @by, updated_at = now(), version = version + 1 where id = @id returning version
                """, new { owner, by = who.User?.Id, id = row.Id }, ct));
            static JsonNode? Person(Guid? id, string? display) => id is null ? null : new JsonObject { ["type"] = "user", ["id"] = id.Value.ToString(), ["name"] = display };
            var changes = new JsonObject { ["$owner"] = new JsonObject { ["from"] = Person(locked.OwnerId, locked.OwnerName), ["to"] = Person(owner, name) } };
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.record_history (record_id, version, action, changes, changed_by) values (@id, @version, 'update', @changes, @by)
                """, new { id = row.Id, version, changes = new Jsonb(changes), by = who.User?.Id }, ct));
            await audit.Write(who, "record.owner_changed", "record", row.Id.ToString(),
                new { form = form.Key, row.Number, from = locked.OwnerId, to = owner, version }, form.WorkspaceId, tx, ct);
        }, ct);
        return await Answer(who, form, row.Id, current, ct);
    }

    private sealed class OwnerRow
    {
        public int Version { get; set; }
        public Guid? OwnerId { get; set; }
        public string? OwnerName { get; set; }
    }
}
