using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>What a save does to the workflow: the transition it takes (null: none — a new record in the initial status) and
/// $resolvedAt (true: set now, false: cleared, null: kept as it is).</summary>
public sealed record WorkflowStep(WorkflowTransition? Transition, bool? Resolved);

/// <summary>
/// A form's workflow (<see cref="WorkflowDef"/>, the current published version's) on its records — in one place, called by
/// <see cref="RecordStore.SaveCore"/>, through which every write of a record goes: the records API (PUT), board, calendar
/// and timeline moves (<see cref="RecordPatch"/>), bulk changes (<see cref="BulkOps"/>, through RecordPatch), Excel imports
/// (<see cref="ExcelIo"/>), automation rules (setField, createRecord) and the process engine (<c>IFormRecords.Save</c>).
/// <list type="bullet">
/// <item>A new record starts in the initial status (an empty status field gets it; another status is refused).</item>
/// <item>Afterwards the status field changes only along a transition from the record's status: taken by someone it
/// allows (its principals, or the people a field of the record names; the system identity passes this check), whose
/// condition holds on the record as it stands, with the fields it requires filled (its validators). Anything else is
/// refused with a Persian reason — a 422 whose errors name the status field (or the required field).</item>
/// <item>Entering a status of the «انجام‌شده» category sets $resolvedAt, leaving it clears it.</item>
/// </list>
/// Who and the condition are decided on the stored record (the values before this save): whoever saves cannot make
/// themselves the reviewer and approve in the same save — nor in two: a who-field names its people only when someone
/// else set it (<see cref="Evaluator.Prepare"/> reads who last changed it). The condition holds for the record as the save leaves it too
/// (<see cref="Saved"/>): a value changed with the transition never passes a condition the saved record fails. They never
/// read values the person may not: the linter keeps
/// sensitive and hidden fields out of conditions and who-fields, and on the records of older versions a field that was
/// sensitive or hidden for someone there reads as empty. The record page and the board ask the same evaluation which
/// transitions a person may take now (<see cref="Evaluator"/>); the actions after a transition are the automation
/// module's rules (<c>IWorkflowActions</c>), queued once by the outbox from the history row the save writes.
/// </summary>
public static class RecordWorkflow
{
    /// <summary>A new record's starting values: the initial status in an empty status field, as a default would be.</summary>
    public static void Seed(ParsedSchema current, ParsedSchema schema, JsonObject data)
    {
        if (current.Workflow is { } wf && schema.Field(wf.Field) is not null && FormValidator.Empty(data[wf.Field])) data[wf.Field] = wf.Initial;
    }

    /// <summary>Checks a save against the workflow: adds the reasons to <paramref name="errors"/> and returns the first
    /// (the refusal's message), or what the save does (null: nothing to do — no workflow, or the status unchanged). For a
    /// new record an empty status field is given the initial status in <paramref name="final"/>.</summary>
    public static async Task<(WorkflowStep? Step, string? Refusal)> Check(Db db, AccessService access, UserContext who, ParsedSchema current,
        ParsedSchema schema, RecordRow? existing, JsonObject final, Dictionary<string, string[]> errors, CancellationToken ct, string? recordStatus = null)
    {
        if (current.Workflow is not { } wf || schema.Field(wf.Field) is null) return (null, null);
        var key = wf.Field;
        string Refuse(string message)
        {
            errors.TryAdd(key, [message]);
            return message;
        }
        var to = J.Text(final[key]);
        if (existing is null)
        {
            if (string.IsNullOrEmpty(to))
            {
                final[key] = wf.Initial;
                to = wf.Initial;
            }
            else if (to != wf.Initial)
                return (null, Refuse($"رکورد تازه با وضعیت «{wf.Label(wf.Initial)}» ثبت می‌شود؛ وضعیت را پس از آن گذارهای گردش کار تغییر می‌دهند."));
            return (new WorkflowStep(null, wf.Status(to)?.Category == "done" ? true : null), null);
        }
        var before = J.Text(existing.Data[key]);
        if (to == before) return (null, null);
        if (string.IsNullOrEmpty(to)) return (null, Refuse($"«{wf.StatusField.Label}» در گردش کار خالی نمی‌ماند."));
        if (wf.Status(to) is not { } target) return (null, Refuse($"«{to}» از وضعیت‌های گردش کار «{wf.StatusField.Label}» نیست."));
        var from = wf.Effective(before);
        // a record saved without a status (or with one the field no longer has) reads as the initial status: given it, nothing moves
        if (from == to) return (null, null);
        if (wf.Find(from, to) is not { } t)
            return (null, Refuse($"گذار از «{wf.Label(from)}» به «{target.Label}» در گردش کار این فرم تعریف نشده است."));
        var eval = (await Evaluator.For(db, access, who, current, ct))!;
        await eval.Prepare([existing], ct);
        if (eval.Refusal(t, existing, schema) is { } why) return (null, Refuse(why));
        // the condition holds for the record the transition moves as well: the values this save gives it (the status it
        // leaves stays), so a value changed in the same save — a PUT, a board's PATCH, a bulk change, a rule — never
        // passes a condition the record it saves fails («مبلغ < ۱٬۰۰۰٬۰۰۰» with the amount raised in the approving save)
        if (eval.ConditionRefusal(t, Saved(existing, final, key, recordStatus), schema, saved: true) is { } after) return (null, Refuse(after));
        string? first = null;
        foreach (var r in t.Require)
        {
            if (schema.Field(r) is not { } rf || !FormValidator.Empty(final[r])) continue;
            var message = $"برای «{t.Label}»، «{rf.Label}» را پر کنید.";
            errors.TryAdd(r, [message]);
            first ??= message;
        }
        if (first is not null) return (null, first);
        var wasDone = wf.Status(from)?.Category == "done";
        var isDone = target.Category == "done";
        return (new WorkflowStep(t, wasDone == isDone ? null : isDone), null);
    }

    /// <summary>The record as a save leaves it, for a transition's condition: the values it saves, its record status, and
    /// in the status field the status it leaves (the transition changes that one itself; a condition naming it reads the
    /// status the record is in, as on the stored record).</summary>
    public static RecordRow Saved(RecordRow existing, JsonObject final, string statusField, string? recordStatus = null)
    {
        var data = FormValidator.Clone(final);
        if (existing.Data.TryGetPropertyValue(statusField, out var stored)) data[statusField] = stored?.DeepClone();
        else data.Remove(statusField);
        return new RecordRow
        {
            Id = existing.Id, FormId = existing.FormId, FormVersion = existing.FormVersion, Number = existing.Number, Data = data,
            Status = recordStatus ?? existing.Status, SecurableId = existing.SecurableId, OwnerId = existing.OwnerId, OrgUnitId = existing.OrgUnitId,
            ProcessInstanceId = existing.ProcessInstanceId, CreatedBy = existing.CreatedBy, CreatedAt = existing.CreatedAt, UpdatedBy = existing.UpdatedBy,
            UpdatedAt = existing.UpdatedAt, Version = existing.Version, DeletedAt = existing.DeletedAt, Title = existing.Title,
            SubmittedAt = existing.SubmittedAt, ResolvedAt = existing.ResolvedAt,
        };
    }

    /// <summary>What publishing a schema finds wrong in its workflow beyond the linter: the people, groups and units its RQL
    /// conditions name, looked up in the directory as the person publishing it may (Persian messages; none when all resolve).</summary>
    public static async Task<List<string>> PublishErrors(Db db, AccessService access, UserContext who, ParsedSchema parsed, CancellationToken ct)
    {
        var errors = new List<string>();
        if (parsed.Workflow is not { } wf) return errors;
        List<RqlField>? fields = null;
        foreach (var t in wf.Transitions)
        {
            if (t.ConditionText is not { } text) continue;
            fields ??= RecordQuery.RqlFields(parsed, canSensitive: false, parsed.Fields.Where(Evaluator.Restricted).Select(f => f.Key).ToHashSet(StringComparer.Ordinal));
            var r = await Rql.ParseResolved(db, access, who, text, fields, DateTime.UtcNow, ct);
            errors.AddRange(r.Errors.Take(3).Select(e => $"شرط گذار «{t.Label}»: {e.Message}"));
        }
        return errors;
    }

    /// <summary>The workflow of a record for the record page: its statuses, the record's status and the transitions the
    /// person may take now (none when they may not edit the record or change its status field). Null without a workflow.</summary>
    public static async Task<JsonObject?> Describe(Db db, AccessService access, UserContext who, ParsedSchema current, ParsedSchema schema, RecordRow row,
        bool canEdit, IReadOnlyDictionary<string, string> fieldAccess, CancellationToken ct)
    {
        if (current.Workflow is not { } wf) return null;
        var eval = canEdit ? await Evaluator.For(db, access, who, current, ct) : null;
        if (eval is not null) await eval.Prepare([row], ct);
        var status = wf.Effective(J.Text(row.Data[wf.Field]));
        return new JsonObject
        {
            ["field"] = wf.Field,
            ["status"] = schema.Field(wf.Field) is null ? null : status,
            ["statuses"] = wf.StatusesJson(),
            ["transitions"] = new JsonArray((eval?.Available(row, schema, fieldAccess) ?? []).Select(t => (JsonNode?)wf.TransitionJson(t)).ToArray()),
        };
    }

    /// <summary>
    /// Which transitions one person may take on records (built once per request: their principals, the compiled
    /// conditions): <see cref="Refusal"/> for one transition, <see cref="Available"/> for a record.
    /// </summary>
    public sealed class Evaluator
    {
        private readonly Db _db;
        private readonly UserContext _who;
        private readonly WorkflowDef _wf;
        private readonly ParsedSchema _current;
        private readonly PrincipalSet? _principals;
        private readonly ConditionContext _context;
        private readonly Dictionary<string, (JsonNode? Condition, string? Error)> _conditions;
        /// <summary>Who last set the who-fields that name the person, per record (<see cref="Prepare"/>): null, the system.</summary>
        private readonly Dictionary<(Guid Record, string Key), Guid?> _setBy = [];
        private readonly HashSet<Guid> _prepared = [];

        private Evaluator(Db db, UserContext who, WorkflowDef wf, ParsedSchema current, PrincipalSet? principals, ConditionContext context,
            Dictionary<string, (JsonNode?, string?)> conditions)
        {
            _db = db;
            _who = who;
            _wf = wf;
            _current = current;
            _principals = principals;
            _context = context;
            _conditions = conditions;
        }

        public WorkflowDef Workflow => _wf;

        /// <summary>The evaluation for a person (null: the form has no workflow). RQL conditions compile now — relative dates
        /// stay relative — with names of people, groups and units looked up in the directory.</summary>
        public static async Task<Evaluator?> For(Db db, AccessService access, UserContext who, ParsedSchema current, CancellationToken ct)
        {
            if (current.Workflow is not { } wf) return null;
            var principals = who.User is { } u ? await access.Principals(u.Id, ct) : null;
            var context = principals?.Context(who.Ip) ?? new ConditionContext { Ip = who.Ip };
            var conditions = new Dictionary<string, (JsonNode?, string?)>(StringComparer.Ordinal);
            List<RqlField>? fields = null;
            foreach (var t in wf.Transitions.Where(t => t.Conditional))
            {
                var condition = Condition.IsEmpty(t.Condition) ? null : RecordSecurity.NormalizeCondition(t.Condition, current);
                string? error = null;
                if (t.ConditionText is { } text)
                {
                    fields ??= RecordQuery.RqlFields(current, canSensitive: true, new HashSet<string>());
                    var parsed = await Rql.ParseResolved(db, access, UserContext.System(), text, fields, DateTime.UtcNow, ct);
                    if (!parsed.Ok) error = $"شرط «{t.Label}» دیگر درست نیست ({parsed.Errors[0].Message})؛ طراح فرم باید آن را اصلاح کند.";
                    else if (parsed.Condition is { } compiled)
                        condition = condition is null ? compiled : new JsonObject { ["all"] = new JsonArray(condition, compiled.DeepClone()) };
                }
                conditions[t.Id] = (condition, error);
            }
            return new Evaluator(db, who, wf, current, principals, context, conditions);
        }

        /// <summary>The form fields among the who-fields of the workflow's transitions (user, users, group, org unit).</summary>
        private IEnumerable<string> FieldKeys => _wf.Transitions.SelectMany(t => t.WhoFields).Where(k => !k.StartsWith('$')).Distinct();

        /// <summary>
        /// Reads who last set the who-fields that name the person on these records (the latest history row that changed
        /// each one, a record's creation included), in one statement: <see cref="Refusal"/> and <see cref="Available"/>
        /// need it for every record they decide on. A who-field names the people who may take a transition only when
        /// someone else put it there — whoever names themselves the reviewer (on the submitting screen, or in any save
        /// before) does not approve through it; one named by another person, a rule or the process engine does.
        /// </summary>
        public async Task Prepare(IEnumerable<RecordRow> rows, CancellationToken ct)
        {
            var keys = FieldKeys.ToList();
            var ids = new List<Guid>();
            var fields = new List<string>();
            foreach (var row in rows)
            {
                if (!_prepared.Add(row.Id) || _principals is not { } p) continue;
                foreach (var key in keys)
                    if (Names(row, key, p)) { ids.Add(row.Id); fields.Add(key); }
            }
            if (ids.Count == 0) return;
            foreach (var r in await _db.Query<(Guid RecordId, string Key, Guid? ChangedBy)>("""
                select k.record_id, k.key, h.changed_by
                from unnest(@ids::uuid[], @fields::text[]) as k(record_id, key)
                join lateral (select x.changed_by from forms.record_history x where x.record_id = k.record_id and jsonb_exists(x.changes, k.key)
                              order by x.id desc limit 1) h on true
                """, new { ids = ids.ToArray(), fields = fields.ToArray() }, ct))
                _setBy[(r.RecordId, r.Key)] = r.ChangedBy;
        }

        /// <summary>Whether a field of the record may name the person (their user, or a group or unit they are in) — whatever
        /// the field's type in the record's version, which <see cref="Allowed"/> decides.</summary>
        private static bool Names(RecordRow row, string key, PrincipalSet p)
        {
            var value = row.Data[key];
            var ids = value is JsonArray list ? list.Select(Id) : [Id(value)];
            return ids.OfType<Guid>().Any(id => PrincipalTypes.Any(type => RecordSecurity.Matches(new PrincipalRefDef(type, id, null), p)));
        }

        private static readonly string[] PrincipalTypes = ["user", "group", "org_unit"];

        /// <summary>Why the person may not take <paramref name="t"/> on the record as it is stored (null: they may).</summary>
        public string? Refusal(WorkflowTransition t, RecordRow row, ParsedSchema schema)
        {
            if (t.Restricted && !_who.IsSystem && Allowed(t, row, schema) is (false, var self))
                return self is null ? $"انجام «{t.Label}» برای شما مجاز نیست." : $"انجام «{t.Label}» برای شما مجاز نیست؛ «{self.Label}» را خودتان تعیین کرده‌اید.";
            return ConditionRefusal(t, row, schema);
        }

        /// <summary>Why the condition of <paramref name="t"/> does not hold on <paramref name="row"/> (null: it holds, or
        /// there is none). <paramref name="saved"/>: the row is the record as a save would leave it (<see cref="Saved"/>).</summary>
        public string? ConditionRefusal(WorkflowTransition t, RecordRow row, ParsedSchema schema, bool saved = false)
        {
            if (!_conditions.TryGetValue(t.Id, out var c)) return null;
            if (c.Error is not null) return c.Error;
            if (c.Condition is null || ConditionEvaluator.Evaluate(c.Condition, name => Value(row, schema, name), _context)) return null;
            return saved ? $"شرط «{t.Label}» با مقدارهای تازهٔ این رکورد برقرار نیست." : $"شرط «{t.Label}» برای این رکورد برقرار نیست.";
        }

        /// <summary>The transitions the person may take now on a record they may edit: none when the status field is hidden
        /// or read-only for them (<paramref name="fieldAccess"/>) or the record's version has no such field.</summary>
        public List<WorkflowTransition> Available(RecordRow row, ParsedSchema schema, IReadOnlyDictionary<string, string> fieldAccess)
        {
            if (row.DeletedAt is not null || schema.Field(_wf.Field) is null || fieldAccess.GetValueOrDefault(_wf.Field) is "hidden" or "readonly") return [];
            var from = _wf.Effective(J.Text(row.Data[_wf.Field]));
            return _wf.Out(from).Where(t => Refusal(t, row, schema) is null).ToList();
        }

        /// <summary>
        /// For the board's moves of a whole column (or of cards it has not loaded): the statuses records of each status may
        /// go to, for this person — the targets of the transitions out of it they could take on some record. A transition
        /// that names people, groups or units they are not among (and no field of the record) is left out, as is one whose
        /// condition no longer compiles; the record's own people fields, its condition and the fields it requires are
        /// decided on each record when the change arrives (<see cref="Check"/>). Empty lists when the person cannot change
        /// the status field (<paramref name="closed"/>: they may not edit the form's records, its workspace is archived, or
        /// the field is hidden or read-only for them).
        /// </summary>
        public JsonObject Targets(bool closed) => new(_wf.Statuses.Select(s => KeyValuePair.Create(s.Value,
            (JsonNode?)new JsonArray(closed ? [] : _wf.Out(s.Value).Where(Possible).Select(t => (JsonNode?)JsonValue.Create(t.To)).ToArray()))));

        private bool Possible(WorkflowTransition t) =>
            !(_conditions.TryGetValue(t.Id, out var c) && c.Error is not null)
            && (!t.Restricted || _who.IsSystem || t.WhoFields.Count > 0 || _principals is { } p && t.Who.Any(r => RecordSecurity.Matches(r, p)));

        /// <summary>Whether the person may take <paramref name="t"/> on the stored record: one of its principals, or named by
        /// a field of the record that someone else set (<see cref="Prepare"/>); <c>Self</c> the field that names them only
        /// because they set it themselves. The owner and the creator ($owner, $createdBy) are no values a person fills in
        /// (the owner changes with list design rights): they name their person as they stand.</summary>
        private (bool Allowed, FieldDef? Self) Allowed(WorkflowTransition t, RecordRow row, ParsedSchema schema)
        {
            if (_principals is not { } p) return (false, null);
            if (t.Who.Any(r => RecordSecurity.Matches(r, p))) return (true, null);
            FieldDef? self = null;
            foreach (var key in t.WhoFields)
            {
                switch (key)
                {
                    case "$owner": if (row.OwnerId == p.UserId) return (true, null); continue;
                    case "$createdBy": if (row.CreatedBy == p.UserId) return (true, null); continue;
                }
                if (schema.Field(key) is not { } f || Closed(f, _current.Field(key))) continue;
                var type = f.Type switch { "user" or "users" => "user", "group" => "group", "orgUnit" => "org_unit", _ => null };
                if (type is null) continue;
                var value = row.Data[key];
                var ids = value is JsonArray list ? list.Select(Id) : [Id(value)];
                if (!ids.OfType<Guid>().Any(id => RecordSecurity.Matches(new PrincipalRefDef(type, id, null), p))) continue;
                if (!_prepared.Contains(row.Id))
                    throw new InvalidOperationException("RecordWorkflow.Evaluator.Prepare must read who set the record's who-fields before deciding on it.");
                if (_setBy.TryGetValue((row.Id, key), out var by) && by is { } setter && setter == p.UserId) { self ??= f; continue; }
                return (true, null);
            }
            return (false, self);
        }

        private static Guid? Id(JsonNode? v) =>
            Guid.TryParse(v is JsonObject o ? J.Str(o, "id") : J.Text(v), out var g) ? g : null;

        /// <summary>A field no condition may read on a record of this version: sensitive there (a grid with sensitive cells too)
        /// or hidden for someone there, or so in the current version.</summary>
        private static bool Closed(FieldDef own, FieldDef? current) => Restricted(own) || current is not null && Restricted(current);

        public static bool Restricted(FieldDef f) =>
            f.Sensitive || f.Type == "grid" && f.Components?.Any(c => c.Sensitive) == true || f.Access is { HiddenFor.Count: > 0 };

        /// <summary>A name in a condition, read from the stored record: its system columns and its fields as the SQL side reads
        /// them (people, groups and units by id, a lookup by its value).</summary>
        private JsonNode? Value(RecordRow row, ParsedSchema schema, string name)
        {
            static JsonNode? Str(string? s) => s is null ? null : JsonValue.Create(s);
            static JsonNode? IdStr(Guid? g) => g is { } x ? JsonValue.Create(x.ToString()) : null;
            static JsonNode? Iso(DateTime? d) => d is { } x ? JsonValue.Create(DateTime.SpecifyKind(x, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture)) : null;
            switch (name)
            {
                case "$number": return Str(row.Number);
                case "$title": return Str(row.Title);
                case "$status": return Str(row.Status);
                case "$createdAt": return Iso(row.CreatedAt);
                case "$updatedAt": return Iso(row.UpdatedAt);
                case "$resolvedAt": return Iso(row.ResolvedAt);
                case "$createdBy": return IdStr(row.CreatedBy);
                case "$owner": return IdStr(row.OwnerId);
                case "$orgUnit": return IdStr(row.OrgUnitId);
                case "$updatedBy": return IdStr(row.UpdatedBy);
            }
            if (schema.Field(name) is not { } f || Closed(f, _current.Field(name))) return null;
            var v = row.Data[name];
            return f.Type switch
            {
                "user" or "group" or "orgUnit" => v is JsonObject o && J.Str(o, "id") is { } id ? JsonValue.Create(id) : null,
                "users" => v is JsonArray ua ? new JsonArray(ua.OfType<JsonObject>().Select(x => J.Str(x, "id")).OfType<string>().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null,
                "files" => v is JsonArray fa ? new JsonArray(fa.OfType<JsonObject>().Select(x => J.Str(x, "name")).OfType<string>().Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null,
                "file" or "image" or "signature" => v is JsonObject fo && J.Str(fo, "name") is { } n ? JsonValue.Create(n) : null,
                "lookup" => v is JsonObject lo ? lo["value"]?.DeepClone() : v?.DeepClone(),
                "grid" => v is JsonArray rows ? new JsonArray(rows.Select(r => (JsonNode?)JsonValue.Create(r?.ToJsonString())).ToArray()) : null,
                _ => v?.DeepClone(),
            };
        }
    }
}
