using System.Globalization;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Validation;

namespace Raval.Modules.Forms.Services;

/// <summary>What a save does to the workflow: the transition it takes (null: none — a new record in the initial status),
/// $resolvedAt (true: set now, false: cleared, null: kept as it is) and the status the transition leaves (the initial one
/// for a record whose stored value is none of the statuses: <see cref="WorkflowDef.Effective"/>).</summary>
public sealed record WorkflowStep(WorkflowTransition? Transition, bool? Resolved, string? From = null);

/// <summary>A transition refused to the person taking it (<see cref="RecordWorkflow.Evaluator.WhoRefusal"/>), from the status
/// the record is in to the one asked for: the save throws <see cref="Raval.Core.Forms.TransitionRefused"/> for it, which the
/// code running its transaction audits once that rolled back.</summary>
public sealed record WorkflowDenial(WorkflowTransition Transition, string From, string To);

/// <summary>A transition a person may take now on a record (<see cref="RecordWorkflow.Evaluator.Available"/>), with the
/// fields of its screen and its required fields they may not fill in the state it leaves the record in (hidden or
/// read-only there: their field access, the open step of the record's case, the form's rules) — the screens leave them out.</summary>
public sealed record Offer(WorkflowTransition Transition, IReadOnlySet<string> Locked);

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
    /// (the refusal's message) — with the transition when it is refused to the person taking it (<see cref="WorkflowDenial"/>)
    /// — or what the save does (null: nothing to do — no workflow, or the status unchanged). For a new record an empty
    /// status field is given the initial status in <paramref name="final"/>.</summary>
    public static async Task<(WorkflowStep? Step, string? Refusal, WorkflowDenial? Denied)> Check(Db db, AccessService access, UserContext who,
        ParsedSchema current, ParsedSchema schema, RecordRow? existing, JsonObject final, Dictionary<string, string[]> errors, CancellationToken ct,
        string? recordStatus = null)
    {
        if (current.Workflow is not { } wf || schema.Field(wf.Field) is null) return (null, null, null);
        var key = wf.Field;
        (WorkflowStep?, string?, WorkflowDenial?) Refuse(string message, WorkflowDenial? denied = null)
        {
            errors.TryAdd(key, [message]);
            return (null, message, denied);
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
                return Refuse($"رکورد تازه با وضعیت «{wf.Label(wf.Initial)}» ثبت می‌شود؛ وضعیت را پس از آن گذارهای گردش کار تغییر می‌دهند.");
            return (new WorkflowStep(null, wf.Status(to)?.Category == "done" ? true : null), null, null);
        }
        var before = J.Text(existing.Data[key]);
        if (to == before) return (null, null, null);
        if (string.IsNullOrEmpty(to)) return Refuse($"«{wf.StatusField.Label}» در گردش کار خالی نمی‌ماند.");
        if (wf.Status(to) is not { } target) return Refuse($"«{to}» از وضعیت‌های گردش کار «{wf.StatusField.Label}» نیست.");
        var from = wf.Effective(before);
        // a record saved without a status (or with one the field no longer has) reads as the initial status: given it, nothing moves
        if (from == to) return (null, null, null);
        if (wf.Find(from, to) is not { } t)
            return Refuse($"گذار از «{wf.Label(from)}» به «{target.Label}» در گردش کار این فرم تعریف نشده است.");
        // the record keeps its version's fields: a status a later version added is no option of its status field there
        if (!Holds(schema.Field(key)!, to))
            return Refuse($"وضعیت «{target.Label}» در نسخه‌ای از فرم که این رکورد با آن ثبت شده است وجود ندارد.");
        var eval = (await Evaluator.For(db, access, who, current, ct))!;
        await eval.Prepare([existing], ct);
        // the person is refused (audited by the code that runs the save's transaction, once it rolled back), before the values
        if (eval.WhoRefusal(t, existing, schema) is { } denied) return Refuse(denied, new WorkflowDenial(t, from, to));
        if (eval.ConditionRefusal(t, existing, schema) is { } why) return Refuse(why);
        // the condition holds for the record the transition moves as well: the values this save gives it (the status it
        // leaves stays), so a value changed in the same save — a PUT, a board's PATCH, a bulk change, a rule — never
        // passes a condition the record it saves fails («مبلغ < ۱٬۰۰۰٬۰۰۰» with the amount raised in the approving save)
        if (eval.ConditionRefusal(t, Saved(existing, final, key, recordStatus), schema, saved: true) is { } after) return Refuse(after);
        string? first = null;
        foreach (var r in t.Require)
        {
            if (schema.Field(r) is not { } rf || !FormValidator.Empty(final[r])) continue;
            var message = $"برای «{t.Label}»، «{rf.Label}» را پر کنید.";
            errors.TryAdd(r, [message]);
            first ??= message;
        }
        if (first is not null) return (null, first, null);
        var wasDone = wf.Status(from)?.Category == "done";
        var isDone = target.Category == "done";
        return (new WorkflowStep(t, wasDone == isDone ? null : isDone, from), null, null);
    }

    /// <summary>Whether the status field of a record's version can hold a status: one of its options there (a status a
    /// later version added is none of them), as the save checks the value.</summary>
    private static bool Holds(FieldDef field, string status) =>
        ValueNormalizer.Normalize(field, JsonValue.Create(status)) is { } value && FormValidator.CheckType(field, value) is null;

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

    /// <summary>Brings $resolvedAt of a form's records in line with the workflow of the version it publishes (in the
    /// publishing transaction), when what decides it differs from the version before — the status field, its statuses and
    /// their categories, the initial status, a workflow added or removed: a record in a «انجام‌شده» status (its stored
    /// value read as <see cref="WorkflowDef.Effective"/>) without a date gets the time its status field last changed (its
    /// latest history row; else its last change), one outside the category loses its date — every record, for a version
    /// without a workflow — and one in line keeps it (the time it entered the category). Saves keep them in line
    /// afterwards. Returns how many records it changed.</summary>
    public static async Task<int> Realign(NpgsqlTransaction tx, Guid formId, WorkflowDef? previous, WorkflowDef? published, CancellationToken ct)
    {
        static string Decides(WorkflowDef? wf) => wf is null ? ""
            : string.Join('\n', [wf.Field, wf.Initial, .. wf.Statuses.Select(s => $"{s.Value}\t{s.Category == "done"}")]);
        if (Decides(previous) == Decides(published)) return 0;
        var c = tx.Connection!;
        if (published is not { } wf)
            return await c.ExecuteAsync(tx.Cmd("update forms.records set resolved_at = null where form_id = @formId and resolved_at is not null",
                new { formId }, ct));
        const string Done = "(case when r.data ->> @field = any(@statuses) then r.data ->> @field else @initial end) = any(@done)";
        return await c.ExecuteAsync(tx.Cmd($"""
            update forms.records r set resolved_at = case when {Done} then coalesce(
                (select max(h.changed_at) from forms.record_history h where h.record_id = r.id and jsonb_exists(h.changes, @field)), r.updated_at) end
            where r.form_id = @formId and ({Done}) = (r.resolved_at is null)
            """, new
            {
                formId, field = wf.Field, initial = wf.Initial, statuses = wf.Statuses.Select(s => s.Value).ToArray(),
                done = wf.Statuses.Where(s => s.Category == "done").Select(s => s.Value).ToArray(),
            }, ct));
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
    /// person may take now (none when they may not edit the record or change its status field; <see cref="Evaluator.Available"/>,
    /// with the open step of the record's case, <paramref name="step"/>). Null without a workflow.</summary>
    public static async Task<JsonObject?> Describe(Db db, AccessService access, UserContext who, ParsedSchema current, ParsedSchema schema, RecordRow row,
        bool canEdit, IReadOnlyDictionary<string, string> fieldAccess, IReadOnlyDictionary<string, string>? step, FormValidator validator, CancellationToken ct)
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
            ["transitions"] = eval?.Offered(row, schema, fieldAccess, step, validator) ?? [],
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
        public string? Refusal(WorkflowTransition t, RecordRow row, ParsedSchema schema) =>
            WhoRefusal(t, row, schema) ?? ConditionRefusal(t, row, schema);

        /// <summary>Why the person may not take the transition on the record (none of the people it allows, or named only by a
        /// who-field they set themselves), or null when they may.</summary>
        public string? WhoRefusal(WorkflowTransition t, RecordRow row, ParsedSchema schema) =>
            t.Restricted && !_who.IsSystem && Allowed(t, row, schema) is (false, var self)
                ? self is null ? $"انجام «{t.Label}» برای شما مجاز نیست." : $"انجام «{t.Label}» برای شما مجاز نیست؛ «{self.Label}» را خودتان تعیین کرده‌اید."
                : null;

        /// <summary>Why the condition of <paramref name="t"/> does not hold on <paramref name="row"/> (null: it holds, or
        /// there is none). <paramref name="saved"/>: the row is the record as a save would leave it (<see cref="Saved"/>).</summary>
        public string? ConditionRefusal(WorkflowTransition t, RecordRow row, ParsedSchema schema, bool saved = false)
        {
            if (!_conditions.TryGetValue(t.Id, out var c)) return null;
            if (c.Error is not null) return c.Error;
            if (c.Condition is null || ConditionEvaluator.Evaluate(c.Condition, name => Value(row, schema, name), _context)) return null;
            return saved ? $"شرط «{t.Label}» با مقدارهای تازهٔ این رکورد برقرار نیست." : $"شرط «{t.Label}» برای این رکورد برقرار نیست.";
        }

        /// <summary>
        /// The transitions the person may take now on a record they may edit, decided as a move along one is
        /// (<see cref="RecordPatch"/>), so that what the record page and the board offer can be taken: none when the record's
        /// version has no status field or it is hidden or read-only for them — their field access
        /// (<paramref name="fieldAccess"/>), the open step of the record's case (<paramref name="step"/>) — and of the
        /// others those to a status the record's version has (a status a later version added is not offered on the records
        /// of earlier ones) the person may take (<see cref="Refusal"/>) whose status field the form's own rules (its visibleIf
        /// and readOnlyIf, its containers') leave editable in the state the transition leaves the record in: the stored data
        /// with the target status. Each comes with the fields of its screen and its required fields that are locked for the
        /// person in that state (<see cref="Offer.Locked"/>); one whose required field the record leaves empty and the person
        /// may not fill there is not offered, as the save would refuse it.
        /// </summary>
        public List<Offer> Available(RecordRow row, ParsedSchema schema, IReadOnlyDictionary<string, string> fieldAccess,
            IReadOnlyDictionary<string, string>? step, FormValidator validator)
        {
            var key = _wf.Field;
            if (row.DeletedAt is not null || !schema.ByKey.TryGetValue(key, out var status) || Barred(key)) return [];
            var states = RecordSecurity.MergeStates(step, fieldAccess);
            var offers = new List<Offer>();
            foreach (var t in _wf.Out(_wf.Effective(J.Text(row.Data[key]))))
            {
                // the record's version must hold the target (a status a later version added is not an option there)
                if (!Holds(status.Field, t.To) || Refusal(t, row, schema) is not null) continue;
                // the record in the transition's target status, for the form's rules (read only when a field decided has some)
                JsonObject? scope = null;
                bool Locked(FieldEntry e)
                {
                    if (Barred(e.Field.Key)) return true;
                    if (!RuleBound(e) && e.Field.Type != "hidden" && !FieldTypes.Computed.Contains(e.Field.Type)) return false;
                    if (scope is null)
                    {
                        var asked = FormValidator.Clone(row.Data);
                        asked[key] = ValueNormalizer.Normalize(status.Field, JsonValue.Create(t.To));
                        scope = FormValidator.Scope(schema, validator.ApplyCalcs(schema, asked));
                    }
                    return !validator.Mode(e, scope, states).Editable;
                }
                if (Locked(status)) continue;
                var locked = t.Screen.Concat(t.Require).Distinct()
                    .Where(k => schema.ByKey.TryGetValue(k, out var e) && Locked(e)).ToHashSet(StringComparer.Ordinal);
                if (t.Require.Any(r => locked.Contains(r) && FormValidator.Empty(row.Data[r]))) continue;
                offers.Add(new Offer(t, locked));
            }
            return offers;

            // hidden or read-only for the person: their field access, the open step of the record's case
            bool Barred(string k) => fieldAccess.GetValueOrDefault(k) is "hidden" or "readonly" || step?.GetValueOrDefault(k) is "hidden" or "readonly";
        }

        /// <summary><see cref="Available"/> as the web reads it (the record page's buttons, a card's moves).</summary>
        public JsonArray Offered(RecordRow row, ParsedSchema schema, IReadOnlyDictionary<string, string> fieldAccess,
            IReadOnlyDictionary<string, string>? step, FormValidator validator) =>
            new(Available(row, schema, fieldAccess, step, validator).Select(o => (JsonNode?)_wf.TransitionJson(o.Transition, o.Locked)).ToArray());

        /// <summary>Whether the form's rules may lock a field: its own visibleIf or readOnlyIf, or a condition of a container around it.</summary>
        private static bool RuleBound(FieldEntry e) =>
            !string.IsNullOrWhiteSpace(e.Field.VisibleIf) || !string.IsNullOrWhiteSpace(e.Field.ReadOnlyIf) || e.ContainerConditions.Count > 0;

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
