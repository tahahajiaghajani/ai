using System.Diagnostics;
using System.Text.Json;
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
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// Executes rules (scoped: one per job or request). A run:
/// <list type="number">
/// <item>re-checks the rule (enabled), its identity (active, still managing the rule; «system» only for a system
/// administrator) and the record (exists, not a draft, readable by the identity — otherwise it does nothing and
/// says why);</item>
/// <item>evaluates the condition on the current record as the identity sees it;</item>
/// <item>runs the record actions — setField, comment, createRecord, setOwner, notify — in one transaction with the
/// record row locked; record writes go through <see cref="IFormRecords.Save"/> (validation, field access,
/// optimistic concurrency, history by the forms module); notifications are inserted there and delivered after
/// commit;</item>
/// <item>then starts processes and, last, sends webhooks.</item>
/// </list>
/// History rows and comments it writes are recorded in auto.produced (rule, depth) for loop protection. A dry run
/// takes the same path inside a transaction that is always rolled back, sends nothing and returns what would happen.
/// </summary>
public sealed class RuleRunner(
    Db db,
    FormsBridge forms,
    IFormRecords records,
    AccessService access,
    Notifier notifier,
    AuditService audit,
    ExpressionEngine expressions,
    SettingsService settings,
    Identities identities,
    WebhookSender webhooks,
    RuleConditions conditions,
    IServiceProvider services,
    ILogger<RuleRunner> log)
{
    private sealed class ActionFailed(int index, string message) : Exception(message)
    {
        public int Index { get; } = index;
    }

    private sealed record EventData(JsonObject? Changes, Guid? ActorId, string? Comment, string? HistoryAction, bool WasDraft);

    private sealed record Outcome(string Status, string? SkipCode, string? Error, JsonArray Actions)
    {
        public static Outcome Skip(string code, string error) => new("skipped", code, error, []);
    }

    /// <summary>One execution: the rule's actions, the log being written, and whether anything may be written.</summary>
    private sealed class Exec
    {
        public required bool Dry { get; init; }
        public required Guid RunId { get; init; }
        public required int Depth { get; init; }
        public required RuleRow Rule { get; init; }
        public List<JsonObject> Actions => Rule.Actions.OfType<JsonObject>().ToList();
        private readonly Dictionary<int, JsonObject> _log = [];

        private JsonObject Entry(int i)
        {
            if (_log.TryGetValue(i, out var e)) return e;
            var a = Actions[i];
            return _log[i] = new JsonObject { ["id"] = Js.Str(a, "id"), ["type"] = Js.Str(a, "type"), ["status"] = "notRun", ["message"] = null };
        }

        public JsonObject Ok(int i, string message, JsonObject? preview = null)
        {
            var e = Entry(i);
            e["status"] = "ok";
            e["message"] = message;
            if (preview is not null && Dry) e["preview"] = preview;
            return e;
        }

        public void Fail(int i, string message, JsonObject? preview = null)
        {
            var e = Entry(i);
            e["status"] = "failed";
            e["message"] = message;
            if (preview is not null && Dry) e["preview"] = preview;
        }

        /// <summary>The record transaction failed at action <paramref name="i"/>: what was done before it is undone.</summary>
        public void RolledBack(int i, string message)
        {
            Fail(i, message);
            if (Dry) return;
            foreach (var (k, e) in _log)
                if (k != i && J(e, "status") is "ok" or "failed")
                {
                    e["status"] = "rolledBack";
                    e["message"] = "با خطای یک اقدام دیگر برگشت داده شد.";
                }
        }

        public string? FirstError() => Ordered().OfType<JsonObject>().Where(e => J(e, "status") == "failed").Select(e => J(e, "message")).FirstOrDefault();

        public JsonArray Ordered() => new(Actions.Select((_, i) => (JsonNode?)Entry(i).DeepClone()).ToArray());

        private static string? J(JsonObject o, string k) => Js.Str(o, k);
    }

    // ================================================================================== real runs (automation.run)

    public async Task<JobOutcome> Run(Guid runId, int attempt, int maxAttempts, CancellationToken ct)
    {
        var run = await db.One<RunRow>($"select {RunRow.Columns} from auto.runs ru where ru.id = @runId", new { runId }, ct);
        if (run is null || run.Status is not ("queued" or "running")) return JobOutcome.Done();
        // still waiting in its rule's line (the hourly cap): it runs when RunQueue.Release lets it through
        if (run.Status == "queued" && run.RunAt is null) return JobOutcome.Done();
        if (run.Status == "running" && run.Actions.Count > 0)
        {
            // its record changes committed before the server stopped: never do them twice
            await Finish(run.Id, new Outcome("failed", null, "اجرا نیمه‌کاره ماند (توقف سرور)؛ اقدام‌های پس از ثبت تغییرات انجام نشد.", run.Actions), null, ct);
            return JobOutcome.Done();
        }
        await db.Exec("update auto.runs set status = 'running', started_at = coalesce(started_at, now()) where id = @runId", new { runId }, ct);
        var sw = Stopwatch.StartNew();
        try
        {
            var outcome = await Execute(run, ct);
            if (outcome.Status == Discarded)
            {
                // a run whose mere existence would tell a hidden value (see RuleContext.TriggerOnHiddenField): not kept
                await db.Exec("delete from auto.runs where id = @runId", new { runId }, ct);
                return JobOutcome.Done(new JsonObject { ["status"] = "discarded" });
            }
            await Finish(run.Id, outcome, sw.ElapsedMilliseconds, ct);
            return JobOutcome.Done(new JsonObject { ["status"] = outcome.Status });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) when (Transient(e) && attempt < maxAttempts)
        {
            log.LogInformation(e, "automation run {Run} will be retried", runId);
            return JobOutcome.Retry("خطای گذرای پایگاه داده؛ دوباره تلاش می‌شود.");
        }
        catch (Exception e)
        {
            log.LogWarning(e, "automation run {Run} failed", runId);
            await Finish(run.Id, new Outcome("failed", null, Transient(e)
                ? "پایگاه داده چند بار پاسخ نداد؛ قاعده اجرا نشد."
                : "خطای داخلی هنگام اجرای قاعده؛ جزئیات در رویدادنگار سرور است.", []), sw.ElapsedMilliseconds, CancellationToken.None);
            return JobOutcome.Done();
        }
    }

    private static bool Transient(Exception e) => e switch
    {
        PostgresException p => p.SqlState is "40001" or "40P01" or "55P03" or "57014" or "53300" || p.SqlState.StartsWith("08", StringComparison.Ordinal),
        NpgsqlException => true,
        TimeoutException => true,
        _ => false,
    };

    private Task Finish(Guid runId, Outcome o, long? ms, CancellationToken ct) => db.Exec("""
        update auto.runs set status = @Status, skip_code = @SkipCode, error = @Error, actions = @actions, finished_at = now(),
          duration_ms = coalesce(@ms, (extract(epoch from now() - coalesce(started_at, created_at)) * 1000)::int)
        where id = @runId
        """, new { runId, o.Status, o.SkipCode, o.Error, actions = new Jsonb(o.Actions), ms = (int?)ms }, ct);

    private async Task<Outcome> Execute(RunRow run, CancellationToken ct)
    {
        var rule = await db.One<RuleRow>($"select {RuleRow.Columns} from auto.rules r where r.id = @id", new { id = run.RuleId }, ct);
        if (rule is null || rule.DeletedAt is not null || !rule.Enabled) return Outcome.Skip(SkipCodes.Disabled, RunQueue.SwitchedOff);
        // switched off and on again since the run was queued (to stop a loop, say): the rule never reacts to events from
        // before it was switched on — the outbox does not queue them either — however long the run waited
        if (run.RuleEnabledAt is { } queuedUnder && rule.EnabledAt > queuedUnder) return Outcome.Skip(SkipCodes.Disabled, RunQueue.SwitchedOnAgain);
        // queued before the rule's workspace was archived: it runs nothing until the workspace is restored (asked again
        // in the run's transaction, below)
        if (await WorkspaceGuard.ArchivedName(db, rule.WorkspaceId, ct) is not null) return Outcome.Skip(SkipCodes.WorkspaceArchived, RunQueue.WorkspaceArchived);
        var identity = await identities.Resolve(rule, ct);
        if (!identity.Ok) return Outcome.Skip(identity.SkipCode!, identity.Error!);
        var who = identity.Who!;
        var form = await forms.Form(run.FormId, ct);
        if (form is null) return Outcome.Skip(SkipCodes.Deleted, "فرم رکورد حذف شده است.");
        var current = await forms.Current(form, ct);
        // the condition JSON and the RQL text (compiled now: relative dates stay relative)
        var (condition, conditionError) = await conditions.Effective(rule, who, current, ct);
        if (conditionError is not null)
        {
            await conditions.Flag(rule.Id, conditionError, ct);
            return new Outcome("failed", null, conditionError, []);
        }
        var ev = await LoadEvent(run.EventKey, run.ActorId, ct);
        var x = new Exec { Dry = false, RunId = run.Id, Depth = run.Depth, Rule = rule };
        RuleContext? ctx = null;
        Outcome? skipped = null;
        string? missing = null;
        try
        {
            await db.Tx(async (c, tx) =>
            {
                // the workspace row key-share locked: an archive waits for the run's changes, a run after it changes nothing
                if (await WorkspaceGuard.Archived(tx, [rule.WorkspaceId], ct) is not null)
                {
                    skipped = Outcome.Skip(SkipCodes.WorkspaceArchived, RunQueue.WorkspaceArchived);
                    return;
                }
                var row = await forms.Record(run.RecordId, tx, lockRow: true, ct);
                if (row is null || row.DeletedAt is not null || row.FormId != form.Id) { skipped = Outcome.Skip(SkipCodes.Deleted, "رکورد حذف شده است."); return; }
                if (row.Status == "draft") { skipped = Outcome.Skip(SkipCodes.Draft, "رکورد پیش‌نویس است؛ قاعده‌ها روی رکوردهای ثبت‌شده اجرا می‌شوند."); return; }
                if (!await forms.CanRead(who, form, current, row, tx, ct))
                {
                    skipped = Outcome.Skip(SkipCodes.NoAccess, "نویسندهٔ قاعده به این رکورد دسترسی ندارد؛ کاری انجام نشد.");
                    return;
                }
                ctx = await Context(tx, rule, form, current, row, who, ev, ct);
                // fields the form no longer has read as false (as in a schedule's SQL): the rules list says so, in the words a
                // schedule of the rule uses, whichever record's run records it
                missing = RuleContext.MissingFieldsWarning(condition, current);
                // the event as the identity may know it: not a change of fields hidden from it
                if (ctx.TriggerOnHiddenField(rule.Def) is { } problem) { skipped = new Outcome(Discarded, null, problem, []); return; }
                if (ctx.OnlyHiddenChanges(rule.Def) is { } hidden) { skipped = Outcome.Skip(SkipCodes.NoAccess, hidden); return; }
                // the rule as it is now (a run can wait hours behind the hourly cap, and the rule be changed meanwhile): its
                // new actions are not for an event its trigger no longer reacts to
                if (!Triggers(rule.Def, run.EventKey, ev, ctx)) { skipped = Outcome.Skip(SkipCodes.Changed, TriggerChanged); return; }
                if (Matches(ctx, condition) is not { } matched) { skipped = new Outcome("failed", null, BadCondition, []); return; }
                if (!matched) { skipped = Outcome.Skip(SkipCodes.Condition, "شرط قاعده برقرار نبود."); return; }
                await Internal(tx, ctx, x, ct);
                // the log committed with the changes: a restarted run knows they are done
                await c.ExecuteAsync(tx.Cmd("update auto.runs set actions = @log where id = @id", new { id = run.Id, log = new Jsonb(x.Ordered()) }, ct));
            }, ct);
        }
        catch (ActionFailed f)
        {
            x.RolledBack(f.Index, f.Message);
            return new Outcome("failed", null, f.Message, x.Ordered());
        }
        if (skipped is { Error: BadCondition } or { Status: Discarded }) await conditions.Flag(rule.Id, skipped.Error!, ct);
        else if (missing is not null) await conditions.Flag(rule.Id, missing, ct);
        if (skipped is not null) return skipped;
        try { await notifier.Flush(); } catch (Exception e) { log.LogDebug(e, "automation: live push failed"); }
        await External(ctx!, x, ct);
        return x.FirstError() is { } error ? new Outcome("failed", null, error, x.Ordered()) : new Outcome("ok", null, null, x.Ordered());
    }

    // ================================================================================== dry run

    /// <summary>What the rule would do on this record now (nothing is written or sent). The person must be able to read the record.</summary>
    public async Task<JsonObject> DryRun(UserContext requester, ValidatedRule v, Guid? ruleId, Guid recordId, CancellationToken ct)
    {
        var row = await forms.Record(recordId, null, lockRow: false, ct);
        var form = row is null ? null : await forms.Form(row.FormId, ct);
        if (row is null || form is null || row.DeletedAt is not null) throw ApiException.NotFound("رکورد پیدا نشد.");
        var current = await forms.Current(form, ct);
        if (!await forms.CanRead(requester, form, current, row, null, ct)) throw ApiException.NotFound("رکورد پیدا نشد.");
        if (v.FormId is { } fid ? fid != row.FormId : form.WorkspaceId != v.WorkspaceId)
            throw ApiException.BadRequest("این رکورد از فرم این قاعده نیست.");
        var who = v.RunAs == "system" ? UserContext.System() : requester;
        var rule = new RuleRow
        {
            Id = ruleId ?? Guid.Empty, WorkspaceId = v.WorkspaceId, FormId = v.FormId, Name = v.Name, Enabled = true, TriggerType = v.TriggerType,
            Trigger = v.Trigger, Condition = v.Condition, ConditionText = v.ConditionText, Actions = v.Actions, RunAs = v.RunAs, OwnerId = requester.Id,
            RateLimit = v.RateLimit,
        };
        var def = rule.Def;
        var (condition, conditionError) = await conditions.Effective(rule, who, current, ct);

        // the event the run would see: the record's latest change (or comment); a button and a schedule have none
        string eventKey = "m:dry", description;
        bool? triggerMatched = null;
        Guid? actor = requester.User?.Id;
        var fromHistory = false;
        if (TriggerTypes.FromHistory(def.Type))
        {
            // files attached or removed (attach / detach rows) change nothing a rule reacts to (TriggerMatch): not the event
            var h = await db.One<(long Id, string Action)>("""
                select id, action from forms.record_history where record_id = @recordId and action not in ('attach', 'detach') order by id desc limit 1
                """, new { recordId }, ct);
            eventKey = h.Id > 0 ? "h:" + h.Id : "m:dry";
            var ev0 = await LoadEvent(eventKey, null, ct);
            actor = ev0.ActorId;
            fromHistory = h.Id > 0;
            triggerMatched = h.Id > 0 ? null : false; // decided below, on the changes as the identity may know them
            description = h.Id > 0 ? "آخرین تغییر ثبت‌شدهٔ رکورد به‌جای رویداد به کار رفت." : "رکورد تاریخچه‌ای ندارد.";
        }
        else if (def.Type == TriggerTypes.Commented)
        {
            // internal comments trigger no rule (Dispatcher): the latest public one stands in for the event
            var cid = await db.Scalar<Guid?>("""
                select id from forms.record_comments where record_id = @recordId and deleted_at is null and visibility = 'public' order by created_at desc, id desc limit 1
                """, new { recordId }, ct);
            eventKey = cid is { } c0 ? "c:" + c0 : "m:dry";
            triggerMatched = cid is not null;
            description = cid is not null ? "آخرین نظر رکورد به‌جای رویداد به کار رفت." : "رکورد نظری ندارد؛ متن نظر خالی فرض شد.";
        }
        else description = def.Type == TriggerTypes.Schedule ? "اجرای زمان‌بندی‌شده روی همین رکورد فرض شد." : "زدن دکمه به دست شما فرض شد.";
        var ev = eventKey.StartsWith("m:", StringComparison.Ordinal) ? new EventData(null, actor, null, null, false) : await LoadEvent(eventKey, actor, ct);

        var x = new Exec { Dry = true, RunId = Guid.Empty, Depth = 1, Rule = rule };
        var result = new JsonObject
        {
            ["record"] = new JsonObject { ["id"] = row.Id, ["number"] = row.Number, ["title"] = row.Title, ["formTitle"] = form.Title },
            ["event"] = description,
            ["triggerMatched"] = triggerMatched,
        };
        string? failure = null;
        await using (var c = await db.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            try
            {
                // the record stays locked until the rollback: what the run reads meanwhile (permissions, settings, schemas)
                // runs on this transaction's connection, never waiting for a second pooled one while holding the lock
                await db.Within(tx, async () =>
                {
                    var locked = await forms.Record(recordId, tx, lockRow: true, ct) ?? throw ApiException.NotFound("رکورد پیدا نشد.");
                    var ctx = await Context(tx, rule, form, current, locked, who, ev, ct);
                    if (fromHistory)
                    {
                        // the change as the identity may know it (changes of fields hidden from it are not theirs to see)
                        triggerMatched = ctx.TriggerHidden(def) is null && TriggerMatch.Matches(def, ev.HistoryAction ?? "", ev.WasDraft, row.Status, ctx.VisibleChanges);
                        result["triggerMatched"] = triggerMatched;
                    }
                    var matched = conditionError is null ? Matches(ctx, condition) : false;
                    result["conditionMet"] = matched == true;
                    failure = conditionError ?? (matched is null ? BadCondition : null);
                    try
                    {
                        await Internal(tx, ctx, x, ct);
                        await External(ctx, x, ct);
                    }
                    catch (ActionFailed f)
                    {
                        x.RolledBack(f.Index, f.Message);
                        failure = f.Message;
                    }
                    return true;
                });
            }
            finally
            {
                await tx.RollbackAsync(CancellationToken.None);
            }
        }
        // drafts are left alone by real runs
        result["wouldRun"] = row.Status != "draft" && triggerMatched != false && result["conditionMet"]?.GetValue<bool>() == true;
        result["error"] = failure is not null ? "با این خطا هیچ تغییری ذخیره نمی‌شد: " + failure
            : row.Status == "draft" ? "رکورد پیش‌نویس است؛ قاعده‌ها فقط روی رکوردهای ثبت‌شده اجرا می‌شوند." : null;
        result["actions"] = x.Ordered();
        return result;
    }

    // ================================================================================== shared

    /// <summary>An outcome whose run is deleted instead of logged (the rule is flagged with the reason).</summary>
    private const string Discarded = "discarded";

    /// <summary>A condition the evaluator cannot read (saved before rules were checked for it): the run fails in Persian.</summary>
    public const string BadCondition = "شرط قاعده درست نیست (مقدار یا مرجعی در آن خوانده نمی‌شود)؛ قاعده کاری انجام نداد. شرط قاعده را اصلاح کنید.";

    public const string TriggerChanged = "محرک قاعده پس از این رویداد تغییر کرده است و قاعده دیگر به این رویداد واکنش نشان نمی‌دهد؛ کاری انجام نشد.";

    /// <summary>
    /// Whether the trigger reacts to the run's event, as the identity may know it (the changes of fields hidden from it left
    /// out, as in a dry run): a history event matched again (the outbox matched the trigger it had then), a comment, a
    /// schedule's occurrence or a button press only for a trigger of that kind.
    /// </summary>
    private static bool Triggers(TriggerDef def, string eventKey, EventData ev, RuleContext ctx)
    {
        if (eventKey.StartsWith("h:", StringComparison.Ordinal))
            return ev.HistoryAction is { } action && TriggerMatch.Matches(def, action, ev.WasDraft, ctx.Status, ctx.VisibleChanges);
        if (eventKey.StartsWith("c:", StringComparison.Ordinal)) return def.Type == TriggerTypes.Commented;
        if (eventKey.StartsWith("s:", StringComparison.Ordinal)) return def.Type == TriggerTypes.Schedule;
        if (eventKey.StartsWith("m:", StringComparison.Ordinal)) return def.Type == TriggerTypes.Manual;
        return true;
    }

    /// <summary>Whether the condition holds (null: it cannot be evaluated).</summary>
    private bool? Matches(RuleContext ctx, JsonNode? condition)
    {
        try { return ctx.Matches(condition); }
        catch (Exception e) when (e is InvalidOperationException or FormatException)
        {
            log.LogWarning(e, "automation: the condition of rule {Rule} cannot be evaluated", ctx.Rule.Id);
            return null;
        }
    }

    private async Task<EventData> LoadEvent(string eventKey, Guid? actor, CancellationToken ct)
    {
        if (eventKey.StartsWith("h:", StringComparison.Ordinal) && long.TryParse(eventKey[2..], out var hid))
        {
            var h = await db.One<(Guid RecordId, string Action, JsonObject? Changes, Guid? ChangedBy)>(
                "select record_id, action, changes, changed_by from forms.record_history where id = @hid", new { hid }, ct);
            if (h.Action is null) return new EventData(null, actor, null, null, false);
            var wasDraft = h.Action == "create" && await db.Scalar<bool>(
                "select exists (select 1 from forms.record_history where record_id = @r and changes -> '$status' ->> 'from' = 'draft')", new { r = h.RecordId }, ct);
            return new EventData(h.Changes, h.ChangedBy ?? actor, null, h.Action, wasDraft);
        }
        if (eventKey.StartsWith("c:", StringComparison.Ordinal) && Guid.TryParse(eventKey[2..], out var cid))
        {
            // never the text of an internal comment (no rule is queued for one; a run queued before cannot read it either)
            var cm = await db.One<(string Body, Guid AuthorId)>("select body, author_id from forms.record_comments where id = @cid and visibility = 'public'", new { cid }, ct);
            return new EventData(null, cm.Body is null ? actor : cm.AuthorId, cm.Body, null, false);
        }
        return new EventData(null, actor, null, null, false);
    }

    private async Task<RuleContext> Context(NpgsqlTransaction tx, RuleRow rule, FormRow form, ParsedSchema current, RecordRow row, UserContext who, EventData ev,
        CancellationToken ct)
    {
        var schema = await forms.Version(form.Id, row.FormVersion, ct, tx) ?? current;
        var canSensitive = who.IsSystem || (await forms.RecordPerms(who, form, row.SecurableId, ct)).Has(Perm.ViewSensitive);
        // a field hidden from the identity in the record's version or in the current one (as the record page decides)
        IReadOnlyDictionary<string, string> fieldAccess = who.IsSystem ? new Dictionary<string, string>() : await forms.FieldAccess(who, schema, current, ct);
        var principal = who.User is { } u ? (await access.Principals(u.Id, ct)).Context() : new ConditionContext();
        var people = new[] { row.OwnerId, row.CreatedBy, row.UpdatedBy, ev.ActorId }.Where(g => g is not null).Select(g => g!.Value).Distinct().ToArray();
        var names = (await tx.Connection!.QueryAsync<(Guid Id, string Name)>(tx.Cmd("""
            select id, display_name from iam.users where id = any(@people)
            union all select id, name from iam.org_units where id = @unit
            """, new { people, unit = row.OrgUnitId }, ct))).GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First().Name);
        return new RuleContext
        {
            Rule = rule, Form = form, Schema = schema, Current = current, Record = row,
            Data = (JsonObject)row.Data.DeepClone(), Original = (JsonObject)row.Data.DeepClone(),
            Who = who, CanViewSensitive = canSensitive, FieldAccess = fieldAccess, Principal = principal,
            Changes = ev.Changes, Action = ev.HistoryAction, ActorId = ev.ActorId, CommentBody = ev.Comment,
            PublicUrl = (await settings.Get<GeneralSettings>(ct)).PublicUrl, Names = names,
            Status = row.Status, OwnerId = row.OwnerId, RecordVersion = row.Version,
        };
    }

    private static string Message(ApiException e) =>
        e.Errors is { Count: > 0 } errors ? $"{e.Message} {string.Join(" ", errors.SelectMany(x => x.Value))}" : e.Message;

    private JsonNode? Compute(RuleContext ctx, JsonObject a) => (Js.Str(a, "mode") ?? "value") switch
    {
        "value" => a["value"]?.DeepClone(),
        "template" => JsonValue.Create(ctx.Render(Js.Str(a, "template"))),
        "expression" => expressions.Evaluate(Js.Str(a, "expression") ?? "", ctx.Variables()),
        "field" => ctx.Source(Js.Str(a, "source") ?? ""),
        _ => throw ApiException.BadRequest("روش مقداردهی شناخته نیست."),
    };

    /// <summary>Equal as the forms module stores them (people by id, numbers by value).</summary>
    private static bool Same(FieldDef f, JsonNode? a, JsonNode? b)
    {
        if (FormsBridge.Empty(a) && FormsBridge.Empty(b)) return true;
        if (FormsBridge.IsPrincipal(f)) return Js.Ids(a).SequenceEqual(Js.Ids(b));
        if (FieldTypes.Numeric.Contains(f.Type)) return ConditionEvaluator.Num(a) == ConditionEvaluator.Num(b);
        if (f.Type == "lookup" && (a is JsonArray || b is JsonArray)) return JsonNode.DeepEquals(FormsBridge.ConditionValue(f, a), FormsBridge.ConditionValue(f, b));
        if (f.Type == "lookup") return Js.Text(a is JsonObject la ? la["value"] : a) == Js.Text(b is JsonObject lb ? lb["value"] : b);
        return JsonNode.DeepEquals(a, b);
    }

    private static Task MarkHistory(NpgsqlConnection c, NpgsqlTransaction? tx, Guid recordId, int version, Exec x, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            insert into auto.produced (event_key, record_id, rule_id, run_id, depth)
            select 'h:' || h.id, h.record_id, @rule, @run, @depth from forms.record_history h
            where h.record_id = @recordId and h.version = @version
            on conflict (event_key) do nothing
            """, new { recordId, version, rule = x.Rule.Id, run = x.RunId, depth = x.Depth }, tx, cancellationToken: ct));

    // ---------------------------------------------------------------------------------- record actions (one transaction)

    private async Task Internal(NpgsqlTransaction tx, RuleContext ctx, Exec x, CancellationToken ct)
    {
        var c = tx.Connection!;
        var actions = x.Actions;
        var pending = new List<(int Index, FieldDef Field, JsonNode? Value)>();
        string? pendingStatus = null;
        var statusIndex = -1;
        var stored = (JsonObject)ctx.Record.Data.DeepClone();
        var storedStatus = ctx.Record.Status;

        async Task Flush()
        {
            if (pending.Count == 0 && pendingStatus is null) return;
            var patch = new JsonObject();
            foreach (var p in pending) patch[p.Field.Key] = FormsBridge.Normalize(p.Field, p.Value);
            var indexes = pending.Select(p => p.Index).Concat(statusIndex >= 0 ? [statusIndex] : []).Order().ToList();
            var differs = pending.Any(p => !Same(p.Field, patch[p.Field.Key], stored[p.Field.Key])) || (pendingStatus is not null && pendingStatus != storedStatus);
            if (!differs)
            {
                foreach (var p in pending) x.Ok(p.Index, $"«{p.Field.Label}» همان مقدار را داشت؛ تغییری لازم نشد.");
                if (statusIndex >= 0) x.Ok(statusIndex, "وضعیت رکورد همان بود.");
            }
            else
            {
                RecordSaveResult saved;
                try
                {
                    // the system's save asks no one whether the case is about them: its author is asked here (a person's save asks them)
                    if (ctx.Who.IsSystem) await NotAboutTheAuthor(ctx, ct);
                    saved = await records.Save(tx, ctx.Who, ctx.Form.Id, ctx.Record.FormVersion, ctx.Record.Id, patch,
                        new RecordSaveOptions(Status: pendingStatus ?? storedStatus, ExpectedVersion: ctx.RecordVersion), ct);
                }
                catch (ApiException e) { throw new ActionFailed(indexes[0], Message(e)); }
                foreach (var p in pending)
                {
                    var preview = new JsonObject { ["field"] = p.Field.Key, ["label"] = p.Field.Label, ["before"] = ctx.Show(p.Field, stored[p.Field.Key]), ["after"] = ctx.Show(p.Field, saved.Data[p.Field.Key]) };
                    if (Same(p.Field, saved.Data[p.Field.Key], patch[p.Field.Key])) x.Ok(p.Index, $"«{p.Field.Label}» تغییر کرد.", preview);
                    else x.Fail(p.Index, $"«{p.Field.Label}» برای نویسندهٔ قاعده در این رکورد قابل ویرایش نبود و تغییر نکرد.", preview);
                }
                if (statusIndex >= 0)
                    x.Ok(statusIndex, $"وضعیت رکورد «{FormsBridge.StatusLabel(pendingStatus!)}» شد.",
                        new JsonObject { ["field"] = "$status", ["label"] = "وضعیت", ["before"] = FormsBridge.StatusLabel(storedStatus), ["after"] = FormsBridge.StatusLabel(pendingStatus!) });
                stored = (JsonObject)saved.Data.DeepClone();
                storedStatus = pendingStatus ?? storedStatus;
                ctx.Data = (JsonObject)saved.Data.DeepClone();
                ctx.Status = storedStatus;
                ctx.RecordVersion = saved.Version;
                if (!x.Dry) await MarkHistory(c, tx, ctx.Record.Id, saved.Version, x, ct);
            }
            pending.Clear();
            pendingStatus = null;
            statusIndex = -1;
        }

        for (var i = 0; i < actions.Count; i++)
        {
            var a = actions[i];
            var type = Js.Str(a, "type") ?? "";
            if (!ActionTypes.Internal(type)) continue;
            try
            {
                switch (type)
                {
                    case ActionTypes.SetField:
                    {
                        var field = Js.Str(a, "field") ?? "";
                        if (field == "$status")
                        {
                            pendingStatus = Js.Text(a["value"]) is "archived" ? "archived" : "submitted";
                            statusIndex = i;
                            ctx.Status = pendingStatus;
                            continue;
                        }
                        var f = ctx.Field(field) ?? throw ApiException.BadRequest($"فیلد «{field}» دیگر در فرم نیست.");
                        var value = RuleContext.Coerce(f, Compute(ctx, a));
                        pending.RemoveAll(p => p.Field.Key == f.Key);
                        pending.Add((i, f, value));
                        ctx.Data[f.Key] = value?.DeepClone();
                        continue;
                    }
                    case ActionTypes.Notify:
                        await Flush();
                        await Notify(tx, ctx, a, i, x, ct);
                        break;
                    case ActionTypes.Comment:
                        await Flush();
                        await Comment(tx, ctx, a, i, x, ct);
                        break;
                    case ActionTypes.CreateRecord:
                        await Flush();
                        await CreateRecord(tx, ctx, a, i, x, ct);
                        break;
                    case ActionTypes.SetOwner:
                        await Flush();
                        await SetOwner(tx, ctx, a, i, x, ct);
                        break;
                }
            }
            catch (ApiException e) { throw new ActionFailed(i, Message(e)); }
        }
        await Flush();
    }

    private async Task Notify(NpgsqlTransaction tx, RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var s = await settings.Get<AutomationSettings>(ct);
        var (people, excluded) = await Recipients(tx, ctx, a, Math.Clamp(s.MaxRecipients, 1, 5000), ct);
        var title = ctx.Render(Js.Str(a, "title"), 200, reading: true);
        if (string.IsNullOrWhiteSpace(title)) title = ctx.Rule.Name;
        var body = ctx.Render(Js.Str(a, "body"), 1000, reading: true);
        if (!x.Dry)
            foreach (var p in people)
                await notifier.Add(tx, new NotificationInput(p.Id, "automation", title, string.IsNullOrWhiteSpace(body) ? null : body, ctx.Link,
                    new { ruleId = ctx.Rule.Id, recordId = ctx.Record.Id, runId = x.RunId }), ct);
        var msg = people.Count == 0 ? "گیرنده‌ای که به رکورد دسترسی داشته باشد پیدا نشد." : $"به {Fa(people.Count)} نفر اعلان شد.";
        if (excluded > 0) msg += $" {Fa(excluded)} نفر به رکورد دسترسی نداشتند و اعلانی نگرفتند.";
        x.Ok(i, msg, new JsonObject
        {
            ["recipients"] = new JsonArray(people.Select(p => (JsonNode?)JsonValue.Create(p.Name)).ToArray()),
            ["excluded"] = excluded,
            ["title"] = title,
            ["body"] = body,
        });
    }

    /// <summary>People of the action who may read the record (the rest are counted, never notified).</summary>
    private async Task<(List<(Guid Id, string Name)> People, int Excluded)> Recipients(NpgsqlTransaction tx, RuleContext ctx, JsonObject a, int max, CancellationToken ct)
    {
        var c = tx.Connection!;
        var users = new HashSet<Guid>(Js.Ids(a["users"]));
        var groups = new HashSet<Guid>(Js.Ids(a["groups"]));
        var units = new HashSet<Guid>();
        var managersOf = new HashSet<Guid>();
        foreach (var key in Js.StrList(a["fields"]))
        {
            if (ctx.Field(key) is not { } f) continue;
            var v = ctx.Value(key); // nothing from a field the identity may not read
            switch (f.Type)
            {
                case "user": if (Js.Id(v) is { } u) users.Add(u); break;
                case "users": users.UnionWith(Js.Ids(v)); break;
                case "group": if (Js.Id(v) is { } g) groups.Add(g); break;
                case "orgUnit": if (Js.Id(v) is { } o) units.Add(o); break;
            }
        }
        foreach (var sp in Js.StrList(a["special"]))
            switch (sp)
            {
                case "owner": if (ctx.OwnerId is { } o) users.Add(o); break;
                case "creator": if (ctx.Record.CreatedBy is { } cb) users.Add(cb); break;
                case "actor": if (ctx.ActorId is { } ac) users.Add(ac); break;
                case "unitManager": if (ctx.Record.OrgUnitId is { } ou) units.Add(ou); break;
                case "ownerManager": if (ctx.OwnerId is { } om) managersOf.Add(om); break;
                case "watchers": users.UnionWith((await forms.Watchers(tx, ctx.Who, ctx.Form, ctx.Record.Id, ct)).Select(w => w.Id)); break;
            }
        if (groups.Count > 0)
            users.UnionWith(await c.QueryAsync<Guid>(tx.Cmd("""
                with recursive g(id) as (
                  select unnest(@groups::uuid[])
                  union
                  select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
                select distinct gm.user_id from iam.group_members gm join g on g.id = gm.group_id
                join iam.groups gr on gr.id = gm.group_id and gr.deleted_at is null
                where gm.expires_at is null or gm.expires_at > now()
                """, new { groups = groups.ToArray() }, ct)));
        if (units.Count > 0)
            users.UnionWith(await c.QueryAsync<Guid>(tx.Cmd("select manager_id from iam.org_units where id = any(@units) and manager_id is not null and deleted_at is null",
                new { units = units.ToArray() }, ct)));
        if (managersOf.Count > 0)
            users.UnionWith(await c.QueryAsync<Guid>(tx.Cmd("select manager_id from iam.users where id = any(@ids) and manager_id is not null",
                new { ids = managersOf.ToArray() }, ct)));
        var people = (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd("""
            select id, display_name from iam.users where id = any(@ids) and status = 'active' and deleted_at is null order by display_name, id
            """, new { ids = users.ToArray() }, ct))).ToList();
        var readable = new List<(Guid, string)>();
        var excluded = Math.Max(0, people.Count - max);
        foreach (var p in people.Take(max))
        {
            var reader = UserContext.For(new SessionUser(p.Id, "", p.Name, null, false, true, false, "automation"));
            if (await forms.CanRead(reader, ctx.Form, ctx.Current, ctx.Record, tx, ct)) readable.Add(p);
            else excluded++;
        }
        return (readable, excluded);
    }

    private async Task Comment(NpgsqlTransaction tx, RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var body = ctx.Render(Js.Str(a, "body"), 4000, reading: true);
        if (string.IsNullOrWhiteSpace(body)) throw ApiException.BadRequest("متن نظر پس از جای‌گذاری خالی ماند.");
        // as on the record page: Comment on this record (a right granted for some records only is none on the others), or
        // owning it
        if (!ctx.Who.IsSystem && !await forms.CanComment(ctx.Who, ctx.Form, ctx.Current, ctx.Record.Id, ctx.OwnerId, tx, ct))
            throw ApiException.Forbidden("نویسندهٔ قاعده اجازهٔ نوشتن نظر روی این رکورد را ندارد.");
        if (!x.Dry)
        {
            var id = Uuid7.New();
            await tx.Connection!.ExecuteAsync(tx.Cmd("insert into forms.record_comments (id, record_id, author_id, body) values (@id, @record, @author, @body)",
                new { id, record = ctx.Record.Id, author = ctx.Who.User?.Id ?? ctx.Rule.OwnerId, body }, ct));
            await tx.Connection!.ExecuteAsync(tx.Cmd("""
                insert into auto.produced (event_key, record_id, rule_id, run_id, depth) values (@key, @record, @rule, @run, @depth) on conflict do nothing
                """, new { key = "c:" + id, record = ctx.Record.Id, rule = x.Rule.Id, run = x.RunId, depth = x.Depth }, ct));
            await audit.Write(ctx.Who, "record.commented", "record", ctx.Record.Id.ToString(),
                new { form = ctx.Form.Key, ctx.Record.Number, comment = id, automation = new { rule = x.Rule.Id, run = x.RunId } }, ctx.Form.WorkspaceId, tx, ct);
        }
        x.Ok(i, "نظر نوشته شد.", new JsonObject { ["body"] = body });
    }

    private JsonNode? MapValue(RuleContext ctx, JsonObject m) => Compute(ctx, m);

    private async Task CreateRecord(NpgsqlTransaction tx, RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var target = Guid.TryParse(Js.Str(a, "formId"), out var fid) ? await forms.Form(fid, ct, tx) : null;
        if (target?.CurrentVersion is not { } version) throw ApiException.BadRequest("فرم مقصد پیدا نشد یا منتشر نشده است.");
        var schema = await forms.Current(target, ct);
        var data = new JsonObject();
        foreach (var m in (a["mapping"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var key = Js.Str(m, "target");
            if (key is null || schema.Field(key) is not { } tf) continue;
            data[key] = RuleContext.Coerce(tf, MapValue(ctx, m));
        }
        var saved = await records.Save(tx, ctx.Who, target.Id, version, null, data, new RecordSaveOptions(Status: "submitted"), ct);
        if (!x.Dry) await MarkHistory(tx.Connection!, tx, saved.RecordId, saved.Version, x, ct);
        var values = new JsonArray();
        foreach (var f in schema.Fields.Where(f => !FormsBridge.Empty(saved.Data[f.Key])).Take(30))
            values.Add(new JsonObject
            {
                ["label"] = f.Label,
                ["value"] = f.Sensitive ? Js.Text(FormsBridge.Mask(f, saved.Data[f.Key])) : FormsBridge.Display(f, saved.Data[f.Key]),
            });
        var e = x.Ok(i, $"رکوردی در فرم «{target.Title}» ساخته شد.", new JsonObject { ["form"] = target.Title, ["values"] = values });
        if (!x.Dry)
        {
            e["recordId"] = saved.RecordId.ToString();
            e["formId"] = target.Id.ToString();
        }
    }

    /// <summary>
    /// Refuses a change of the record of a case — its fields, its status, its owner — by a rule an open step of the case is
    /// about the author of (StepSubject): the record's own paths refuse them the change while the step is open, and their
    /// rule is theirs, whether it runs as them or as the system (which skips the record's permissions, not its author's
    /// being the person the case is about).
    /// </summary>
    private async Task NotAboutTheAuthor(RuleContext ctx, CancellationToken ct)
    {
        if (ctx.Record.ProcessInstanceId is null) return;
        var author = ctx.Who.IsSystem ? await identities.Person(ctx.Rule.OwnerId, "automation:" + ctx.Rule.Id, ct) : ctx.Who;
        if (author is not null && await forms.AboutThem(author, ctx.Record, ct)) throw StepSubject.Refusal();
    }

    private async Task SetOwner(NpgsqlTransaction tx, RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var c = tx.Connection!;
        Guid? owner = (Js.Str(a, "source") ?? "user") switch
        {
            "field" => Js.Id(ctx.Value(Js.Str(a, "field") ?? "")),
            "user" => Js.Id(a["user"]),
            "creator" => ctx.Record.CreatedBy,
            "actor" => ctx.ActorId,
            _ => null,
        };
        if (owner is null) throw ApiException.BadRequest("مالک تازه مشخص نشد (فیلد یا انجام‌دهنده خالی است).");
        var name = await c.ExecuteScalarAsync<string?>(tx.Cmd("select display_name from iam.users where id = @owner and status = 'active' and deleted_at is null", new { owner }, ct))
            ?? throw ApiException.BadRequest("کاربری که مالک می‌شود فعال نیست.");
        if (!ctx.Who.IsSystem)
        {
            if (!await forms.Can(ctx.Who, ctx.Form, ctx.Current, ctx.Record.Id, Perm.EditItems, tx, ct))
                throw ApiException.Forbidden("نویسندهٔ قاعده اجازهٔ ویرایش این رکورد را ندارد.");
            if (!(await forms.RecordPerms(ctx.Who, ctx.Form, ctx.Record.SecurableId, ct)).Has(Perm.ManageLists))
                throw ApiException.Forbidden("تغییر مالک رکورد دسترسی طراحی فهرست می‌خواهد.");
        }
        // the record of a case changes hands by the case's managers while a step of it is about the rule's author (as RecordPatch)
        await NotAboutTheAuthor(ctx, ct);
        var preview = new JsonObject { ["owner"] = name };
        if (owner == ctx.OwnerId) { x.Ok(i, "مالک رکورد همان بود.", preview); return; }
        if (!x.Dry)
        {
            await c.ExecuteAsync(tx.Cmd("update forms.records set owner_id = @owner where id = @id", new { owner, id = ctx.Record.Id }, ct));
            await audit.Write(ctx.Who, "record.owner_changed", "record", ctx.Record.Id.ToString(),
                new { form = ctx.Form.Key, ctx.Record.Number, from = ctx.OwnerId, to = owner, automation = new { rule = x.Rule.Id, run = x.RunId } }, ctx.Form.WorkspaceId, tx, ct);
        }
        ctx.OwnerId = owner;
        ctx.Names[owner.Value] = name;
        x.Ok(i, "مالک رکورد تغییر کرد.", preview);
    }

    // ---------------------------------------------------------------------------------- after commit: processes, then webhooks

    private async Task External(RuleContext ctx, Exec x, CancellationToken ct)
    {
        var actions = x.Actions;
        foreach (var (a, i) in actions.Select((a, i) => (a, i)).Where(t => Js.Str(t.a, "type") == ActionTypes.StartProcess))
        {
            try { await StartProcess(ctx, a, i, x, ct); }
            catch (ApiException e) { x.Fail(i, Message(e)); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "automation: process start of rule {Rule} failed", x.Rule.Id);
                x.Fail(i, "شروع فرایند با خطا روبه‌رو شد.");
            }
        }
        foreach (var (a, i) in actions.Select((a, i) => (a, i)).Where(t => Js.Str(t.a, "type") == ActionTypes.Webhook))
        {
            try { await Webhook(ctx, a, i, x, ct); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "automation: webhook of rule {Rule} failed", x.Rule.Id);
                x.Fail(i, "فراخوانی وب‌هوک با خطا روبه‌رو شد.");
            }
        }
    }

    private async Task StartProcess(RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var key = Js.Str(a, "processKey") ?? "";
        var p = await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where key = @key and deleted_at is null", new { key }, ct)
            ?? throw ApiException.NotFound($"فرایند «{key}» پیدا نشد.");
        if (p.Status != "published" || p.CurrentVersion is null) throw ApiException.BadRequest($"فرایند «{p.Name}» منتشر نشده است.");
        if (!ctx.Who.IsSystem && !await access.Has(ctx.Who, p.SecurableId, Perm.StartProcess, ct))
            throw ApiException.Forbidden($"نویسندهٔ قاعده اجازهٔ شروع فرایند «{p.Name}» را ندارد.");
        var data = new JsonObject();
        foreach (var m in (a["mapping"] as JsonArray ?? []).OfType<JsonObject>())
            if (Js.Str(m, "target") is { } target && JsonVars.IsIdentifier(target)) data[target] = MapValue(ctx, m);
        var businessKey = Js.Str(a, "businessKey") is { Length: > 0 } bk ? ctx.Render(bk, 300) : null;
        if (x.Dry)
        {
            x.Ok(i, $"فرایند «{p.Name}» شروع می‌شد.", new JsonObject
            {
                ["process"] = p.Name,
                ["businessKey"] = businessKey,
                ["variables"] = new JsonArray(data.Select(kv => (JsonNode?)new JsonObject { ["name"] = kv.Key, ["value"] = Preview(ctx, kv.Value) }).ToArray()),
            });
            return;
        }
        var engine = services.GetRequiredService<ProcessEngine>();
        // the case's start record is this run's doing too (a rule on that form must not loop back here, and chains count
        // on): marked in the case's own transaction, so the outbox never sees the record without the mark
        await engine.Start(ctx.Who, p, new StartInput(data, businessKey), ct, (run, instanceId) => run.C.ExecuteAsync(run.Tx.Cmd("""
            insert into auto.produced (event_key, record_id, rule_id, run_id, depth)
            select 'h:' || h.id, h.record_id, @rule, @run, @depth
            from bpm.instances i join forms.record_history h on h.record_id = i.record_id
            where i.id = @instanceId
            on conflict (event_key) do nothing
            """, new { instanceId, rule = x.Rule.Id, run = x.RunId, depth = x.Depth }, ct)));
        x.Ok(i, $"پروندهٔ فرایند «{p.Name}» شروع شد.");
    }

    private static string Preview(RuleContext ctx, JsonNode? v) => v switch
    {
        null => "",
        JsonValue => Js.Text(v) ?? "",
        JsonObject o => Js.Str(o, "name") ?? Js.Str(o, "label") ?? o.ToJsonString(),
        _ => v.ToJsonString(),
    };

    private async Task Webhook(RuleContext ctx, JsonObject a, int i, Exec x, CancellationToken ct)
    {
        var url = Js.Str(a, "url") ?? "";
        var body = WebhookBody(ctx, a, x).ToJsonString(new JsonSerializerOptions { WriteIndented = x.Dry, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var check = WebhookSender.CheckUrl(url, await webhooks.AllowedHosts(ct));
        var host = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;
        if (x.Dry)
        {
            var preview = new JsonObject { ["url"] = url, ["body"] = body };
            if (check is not null) x.Fail(i, check, preview);
            else x.Ok(i, $"به «{host}» فرستاده می‌شد.", preview);
            return;
        }
        if (check is not null) { x.Fail(i, check); return; }
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (a["headers"] is JsonObject h) foreach (var (k, v) in h) if (Js.Text(v) is { } hv) headers[k] = hv;
        if (a["secretHeader"] is JsonObject sh && Js.Str(sh, "name") is { } sn)
        {
            var secret = webhooks.Decrypt(Js.Str(sh, "value"));
            if (secret is null) { x.Fail(i, "مقدار محرمانهٔ سرآیند خوانده نشد؛ قاعده را دوباره ذخیره کنید."); return; }
            headers[sn] = secret;
        }
        var delivery = await webhooks.Send(url, body, headers, x.RunId, ct);
        await audit.Write(ctx.Who, "automation.webhook_sent", "automation_rule", x.Rule.Id.ToString(),
            new { run = x.RunId, record = ctx.Record.Id, host, status = delivery.Status, ok = delivery.Ok }, ctx.Form.WorkspaceId, ct: ct);
        if (delivery.Ok) x.Ok(i, $"«{host}»: {delivery.Message}");
        else x.Fail(i, $"«{host}»: {delivery.Message}");
    }

    /// <summary>The JSON a webhook posts: record facts and the chosen fields — never sensitive fields, nor fields hidden
    /// from anyone (in the record's version or in the current one).</summary>
    private static JsonObject WebhookBody(RuleContext ctx, JsonObject a, Exec x)
    {
        var chosen = a["fields"] is JsonArray ? Js.StrList(a["fields"]) : ctx.Schema.Fields.Select(f => f.Key).ToList();
        var allowed = chosen.Select(ctx.Field).Where(f => f is not null && !ctx.Sensitive(f.Key) && !ctx.HiddenForSome(f.Key) && !ctx.Invisible(f)
            && !FormsBridge.IsFileOrGrid(f) && f.Type is not "signature").Select(f => f!).ToList();
        var data = new JsonObject();
        foreach (var f in allowed) data[f.Key] = ctx.Data[f.Key]?.DeepClone();
        var body = new JsonObject
        {
            ["event"] = new JsonObject
            {
                ["type"] = ctx.Rule.TriggerType,
                ["rule"] = new JsonObject { ["id"] = ctx.Rule.Id.ToString(), ["name"] = ctx.Rule.Name },
                ["runId"] = x.RunId.ToString(),
                ["at"] = DateTime.UtcNow.ToString("O"),
            },
            ["record"] = new JsonObject
            {
                ["id"] = ctx.Record.Id.ToString(),
                ["number"] = ctx.Record.Number,
                ["title"] = ctx.Record.Title,
                ["status"] = ctx.Status,
                ["form"] = new JsonObject { ["id"] = ctx.Form.Id.ToString(), ["key"] = ctx.Form.Key, ["title"] = ctx.Form.Title },
                ["link"] = ctx.FullLink,
                ["data"] = data,
            },
            ["changed"] = new JsonArray(ctx.ChangedKeys.Where(k => k == "$status" || allowed.Any(f => f.Key == k)).Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
        };
        if (Js.Bool(a, "includePrevious"))
        {
            var previous = new JsonObject();
            foreach (var f in allowed) previous[f.Key] = ctx.Previous(f.Key);
            body["previous"] = previous;
        }
        return body;
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
