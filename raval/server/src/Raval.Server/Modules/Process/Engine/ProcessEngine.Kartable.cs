using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>A task's form as one person reads it (<see cref="ProcessEngine.ReadTask"/>): <see cref="RecordId"/> is a record
/// of the form <see cref="FormId"/> (<see cref="ProcessEngine.RecordOf"/>).</summary>
public sealed record TaskReading(JsonObject? Schema, Dictionary<string, string>? States, JsonObject Data, Guid? RecordId, string Mode, bool OwnDraft,
    Guid? FormId = null);

/// <summary>An initial («پاراف»): the seal of the case data the page showed (checked when given) and an optional note.</summary>
public sealed record SealInput(string? Seal, string? Note);

/// <summary>A signature («امضا»): as an initial, plus the account's password — or the authenticator's code for people with two-step sign-in.</summary>
public sealed record SignInput(string? Seal, string? Note, string? Password, string? Code);

public sealed record SealResult(string Seal, DateTime At);

/// <summary>
/// Kartable acts bound to the person: initials and signatures over a seal of the case data they read (keyed by the server,
/// <see cref="ProcessEngine.SealOf"/>), and the recall of a forward its receiver has not opened yet.
/// </summary>
public sealed partial class ProcessEngine
{
    // ------------------------------------------------------------------------------------------ what a person reads
    /// <summary>
    /// The schema, the step's field states and the data of a task's form as <paramref name="who"/> reads it: their own draft
    /// when <paramref name="withDraft"/> and they saved one, else the case record (the task's own data once done, else the
    /// case variables the form has), read as the record page reads it — sensitive values masked without ViewSensitive,
    /// fields hidden from them removed — and without the fields this step hides. Null when the step has no form.
    /// </summary>
    public async Task<TaskReading?> ReadTask(UserContext who, TaskRow task, InstanceRow inst, bool withDraft, CancellationToken ct)
    {
        if (task.FormKey is null) return null;
        var (mode, recordId) = RecordOf(task, inst);
        JsonObject? schema = null;
        Dictionary<string, string>? states;
        IReadOnlyList<FormField>? fields = null;
        if (Forms is { } forms && task.FormId is { } fid && await forms.GetForm(fid, task.FormVersion, ct) is { } def)
        {
            schema = def.Schema;
            fields = forms.Fields(def.Schema);
            states = EffectiveStates(task.FieldStates, task.Config?["defaultFieldState"].S(), fields);
        }
        else states = EffectiveStates(task.FieldStates, null, null);
        var ownDraft = withDraft && who.User is { } u && task.DraftBy == u.Id && task.Data is not null;
        JsonObject data;
        if (ownDraft) data = (JsonObject)task.Data!.DeepClone();
        else if (recordId is { } rid && Forms is { } f2 && await f2.GetRecordData(rid, ct) is { } rec) data = rec;
        else if (task.Status is "completed" && task.Data is { } done) data = (JsonObject)done.DeepClone();
        else
        {
            data = [];
            foreach (var (k, v) in inst.Variables)
                if (k is not ("tasks" or "outcome") && (fields is null || fields.Any(x => x.Key == k))) data[k] = v?.DeepClone();
        }
        if (!ownDraft && Forms is { } f3 && task.FormId is { } formId) data = await f3.ForReader(who, formId, task.FormVersion, recordId, data, ct);
        if (states is not null)
            foreach (var (k, st) in states)
                if (st == "hidden") data.Remove(k);
        return new TaskReading(schema, states, data, recordId, mode, ownDraft, task.FormId);
    }

    /// <summary>
    /// The record a step's form reads and saves, with the mode it does so in: the case record when the step edits it
    /// («پرونده»), else the step's own record («کار»; none before the step is done). Only a step of the case record's form
    /// edits the case record — its form would read another form's record by its own rules (sensitive fields of the other
    /// form unmasked, hidden ones shown) and could not save it. The engine makes steps of mode «پرونده» before the case has
    /// a record (parallel steps of different forms, the first to save fixing the case's form), and the designer may give
    /// «رکورد پرونده» to any form: such a step on another form keeps a record of its own, as in mode «کار».
    /// </summary>
    public static (string Mode, Guid? RecordId) RecordOf(TaskRow task, InstanceRow inst)
    {
        if ((task.Config?["formMode"].S() ?? "case") == "case"
            && (inst.RecordId is null || inst.CaseFormKey is null || inst.CaseFormKey == task.FormKey))
            return ("case", inst.RecordId);
        // a step made in mode «پرونده» once the case had a record of another form was given that record: it is not its own
        return ("task", task.RecordId is { } own && own != inst.RecordId ? own : null);
    }

    /// <summary>The start event where the initiator filled in the case record: the none start event with the case form (the
    /// field states the initiator had there are theirs on the record, <see cref="ReadStart"/>, and when it comes back to them).</summary>
    public static FlowNode? InitiatorStart(ProcessModel model, string caseKey) =>
        model.NoneStarts(null).FirstOrDefault(n => n.Obj("form")?["key"].S() == caseKey);

    /// <summary>
    /// The case record as its initiator reads it through the start form they filled it in with (<see cref="InitiatorStart"/>):
    /// the start form's field states over the record as it is now, read as a task page reads it (<see cref="ReadTask"/>,
    /// never a draft). Null when no start form filled in the case record: a called case (started by its caller), a case
    /// whose record a step saved first.
    /// </summary>
    public async Task<TaskReading?> ReadStart(UserContext who, InstanceRow inst, CancellationToken ct)
    {
        if (inst.ParentInstanceId is not null || inst.RecordId is null || inst.CaseFormKey is not { } caseKey || Forms is not { } forms) return null;
        if (InitiatorStart(await models.Get(inst.VersionId, ct: ct), caseKey) is not { } start) return null;
        // the start form as the start page serves it (the version the start event names, else the published one)
        if (await forms.GetFormByKey(caseKey, start.Obj("form")?["version"].I(), ct) is not { } def) return null;
        var page = new TaskRow
        {
            InstanceId = inst.Id, ProcessId = inst.ProcessId, NodeId = start.Id, Name = start.DisplayName, Kind = "start", Status = "completed",
            FormId = def.Id, FormVersion = def.Version, FormKey = caseKey, RecordId = inst.RecordId,
            FieldStates = start.Obj("fieldStates")?.DeepClone() as JsonObject,
            Config = new JsonObject { ["formMode"] = "case", ["defaultFieldState"] = start.Str("defaultFieldState") },
        };
        return await ReadTask(who, page, inst, withDraft: false, ct);
    }

    private static readonly JsonSerializerOptions CanonicalText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>What the key of the seals is derived for (<see cref="SecretProtector.DeriveKey"/>).</summary>
    public const string SealKeyPurpose = "raval/bpm/task-seal/v2";

    /// <summary>Whether initials and signatures can be sealed: the seal's key comes from the installation's master key.</summary>
    public bool CanSeal => services.GetService<SecretProtector>() is not null;

    private byte[] SealKey() =>
        (services.GetService<SecretProtector>()
         ?? throw new ApiException(503, "no_master_key", "کلید اصلی رمزنگاری (security.masterKey) پیکربندی نشده است؛ پاراف و امضا ممکن نیست."))
        .DeriveKey(SealKeyPurpose);

    /// <summary>
    /// The seal of a task's page: HMAC-SHA-256 (hex), under a key derived from the installation's master key, of the case
    /// data <paramref name="who"/> reads there — the saved form data as <see cref="ReadTask"/> gives it (masked values as they
    /// see them, never their own unsent draft) and the case's files (name and content hash) — with the case, the task and
    /// its step, as canonical JSON (keys sorted, no spaces). The case history and the printout show it to everyone who may
    /// read the case, among them people who read masked or not at all a value the signer read in full: keyed, a seal cannot
    /// be recomputed off the server, so nothing of that value can be guessed from it (a plain hash of the rest of what they
    /// read and a few guessed digits would give it away).
    /// </summary>
    public async Task<string> SealOf(UserContext who, TaskRow task, InstanceRow inst, CancellationToken ct, TaskReading? reading = null)
    {
        var key = SealKey();
        reading ??= await ReadTask(who, task, inst, withDraft: false, ct);
        var files = await db.Query<(Guid Id, string Name, string Sha256)>("""
            select a.id, a.name, b.sha256 from bpm.attachments a join core.blobs b on b.id = a.blob_id
            where a.instance_id = @id and a.deleted_at is null order by a.id
            """, new { id = inst.Id }, ct);
        var doc = new JsonObject
        {
            ["v"] = 2,
            ["instance"] = inst.Id.ToString(),
            ["number"] = inst.Number,
            ["task"] = task.Id.ToString(),
            ["node"] = task.NodeId,
            ["data"] = reading?.Data.DeepClone(),
            ["files"] = new JsonArray(files.Select(f => (JsonNode?)new JsonObject { ["id"] = f.Id.ToString(), ["name"] = f.Name, ["sha256"] = f.Sha256 }).ToArray()),
        };
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(Canonical(doc))));
    }

    /// <summary>JSON with object keys in ordinal order and no insignificant spaces (strings escaped minimally).</summary>
    public static string Canonical(JsonNode? node)
    {
        var sb = new StringBuilder();
        Write(node);
        return sb.ToString();

        void Write(JsonNode? n)
        {
            switch (n)
            {
                case null:
                    sb.Append("null");
                    break;
                case JsonObject o:
                    sb.Append('{');
                    var first = true;
                    foreach (var (k, v) in o.OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    {
                        if (!first) sb.Append(',');
                        first = false;
                        sb.Append(JsonSerializer.Serialize(k, CanonicalText)).Append(':');
                        Write(v);
                    }
                    sb.Append('}');
                    break;
                case JsonArray a:
                    sb.Append('[');
                    for (var i = 0; i < a.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        Write(a[i]);
                    }
                    sb.Append(']');
                    break;
                default:
                    sb.Append(n.ToJsonString(CanonicalText));
                    break;
            }
        }
    }

    // ------------------------------------------------------------------------------------------ initials and signatures
    /// <summary>An initial («پاراف») by the step's holder: the person, the time, the step and the seal of the case data they read
    /// are recorded in the task's actions (and the case history), audited.</summary>
    public Task<SealResult> Paraf(UserContext who, Guid taskId, SealInput input, bool bulk, CancellationToken ct) =>
        Attest(who, taskId, "paraf", input.Seal, input.Note, null, bulk, ct);

    /// <summary>
    /// A signature («امضا»): as an initial, after the person proves again it is them, in their own session (never with an API
    /// token) — their password, or their second factor when they enrolled two-step sign-in: the authenticator's code or one
    /// of their recovery codes (<see cref="AuthModule.Reauthenticate"/>; wrong answers count toward the lockout). The step
    /// must be theirs first, so the endpoint checks nobody's password for work they do not hold.
    /// </summary>
    public async Task<SealResult> Sign(UserContext who, Guid taskId, SignInput input, CancellationToken ct)
    {
        await TaskOp(who, taskId, async (run, inst, task) =>
        {
            EnsureWorkable(inst, task);
            await Holder(run, who, task, inst, ct);
        }, ct);
        var method = await AuthModule.Reauthenticate(who, input.Password, input.Code, services, ct);
        return await Attest(who, taskId, "sign", input.Seal, input.Note, method, false, ct);
    }

    private async Task<SealResult> Attest(UserContext who, Guid taskId, string act, string? seal, string? note, string? method, bool bulk, CancellationToken ct)
    {
        note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (note?.Length > 2000) throw ApiException.BadRequest("یادداشت بیش از حد طولانی است.");
        SealResult result = null!;
        await TaskOp(who, taskId, async (run, inst, task) =>
        {
            EnsureWorkable(inst, task);
            var acting = await Holder(run, who, task, inst, ct);
            var hash = await SealOf(who, task, inst.Row, ct);
            if (!string.IsNullOrWhiteSpace(seal) && !string.Equals(seal.Trim(), hash, StringComparison.OrdinalIgnoreCase))
                throw ApiException.Conflict("دادهٔ پرونده پس از باز کردن این صفحه تغییر کرده است؛ صفحه را تازه کنید و دوباره بررسی کنید.", "seal_changed");
            var label = act == "sign" ? "امضا" : "پاراف";
            if (await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("""
                    select exists(select 1 from bpm.task_actions where task_id = @id and action = @act and actor_id = @actor
                      and on_behalf_of is not distinct from @behalf and data->>'seal' = @hash)
                    """, new { id = task.Id, act, actor = acting.UserId, behalf = acting.OnBehalfOf, hash }, ct)))
                throw ApiException.Conflict($"این پرونده را با همین داده پیش‌تر {label} کرده‌اید.", "already_sealed");
            var data = new JsonObject { ["seal"] = hash, ["nodeId"] = task.NodeId, ["step"] = task.Name };
            if (method is not null) data["method"] = method;
            if (bulk) data["bulk"] = true;
            await run.TaskAction(inst.Row.Id, task.Id, act, acting.UserId, acting.OnBehalfOf, null, note, data);
            await AffectCase(run, inst.Row.Id, task.Id, ct);
            await audit.Write(who, act == "sign" ? "process.task_signed" : "process.task_parafed", "task", task.Id.ToString(),
                new { instance = inst.Row.Number, step = task.Name, seal = hash, method, bulk, onBehalfOf = acting.OnBehalfOf }, inst.Process.WorkspaceId, run.Tx, ct);
            result = new SealResult(hash, run.Now);
        }, ct);
        return result;
    }

    // ------------------------------------------------------------------------------------------ handovers, opening, recall
    /// <summary>SQL: the latest change of the holder of task <paramref name="t"/> (alias) — a forward, delegation, claim, release,
    /// reassignment, an escalation that reassigned it, a recall — as (action, actor_id, data).</summary>
    public static string LastHandoverSql(string t) => $"""
        select a.action, a.actor_id, a.data from bpm.task_actions a
        where a.task_id = {t}.id and a.action in ('forward', 'delegate', 'claim', 'unclaim', 'reassign', 'escalate', 'recall')
          and (a.action <> 'escalate' or a.data->>'action' = 'reassign')
        order by a.created_at desc, a.id desc limit 1
        """;

    /// <summary>SQL condition: task <paramref name="t"/> can be recalled by @<paramref name="me"/> — still open, its last handover a
    /// forward of theirs that kept what it replaced, and nobody it went to has opened or claimed it since.</summary>
    public static string RecallableSql(string t, string me) => $"""
        ({t}.status = 'open' and {t}.opened_at is null and exists (
          select 1 from ({LastHandoverSql(t)}) lh
          where lh.action = 'forward' and lh.actor_id = @{me} and jsonb_exists(lh.data, 'before') and (lh.data->>'targetType' = 'user' or {t}.assignee_id is null)))
        """;

    public async Task<bool> CanRecall(Guid userId, Guid taskId, CancellationToken ct) =>
        await db.Scalar<bool>($"select exists(select 1 from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.id = @taskId and i.status = 'active' and {RecallableSql("t", "me")})",
            new { taskId, me = userId }, ct);

    /// <summary>SQL: @me, who holds task @taskId (not the one who last handed it over), has it open: a forward of it can no
    /// longer be recalled. Only the first opening since the last handover is kept.</summary>
    private static readonly string OpenedSql = $"""
        update bpm.tasks t set opened_at = now(), opened_by = @me
        where t.id = @taskId and t.opened_at is null and t.status in ('open', 'waiting')
          and not exists (select 1 from ({LastHandoverSql("t")}) lh where lh.actor_id = @me)
        """;

    /// <summary>A holder acts on the task (an initial, a signature, a draft, a CC, a request for information …): they have it
    /// open, whether or not they opened its page (the kartable's bulk actions do not).</summary>
    private static Task Opened(EngineRun run, Acting acting, TaskRow task, CancellationToken ct) =>
        run.C.ExecuteAsync(run.Tx.Cmd(OpenedSql, new { taskId = task.Id, me = acting.UserId }, ct));

    /// <summary>
    /// <paramref name="who"/> read the case — a task page of it, its page, its printout, its summary — or wrote in it (a
    /// comment, a file): every open task of the case forwarded to them (to them, to someone they act for, or to a queue they
    /// are in) counts as opened, so the forward can no longer be recalled (<see cref="Recall"/>). The one who forwarded it
    /// does not count. Inside an engine run (<paramref name="run"/>) in its transaction.
    /// </summary>
    public async Task MarkCaseOpened(UserContext who, InstanceRow inst, ProcessRow p, CancellationToken ct, EngineRun? run = null)
    {
        if (who.User is not { } u) return;
        var sql = $"""
            select {TaskRow.Columns} from bpm.tasks t
            where t.instance_id = @id and t.status in ('open', 'waiting') and t.opened_at is null
              and exists (select 1 from ({LastHandoverSql("t")}) lh where lh.action = 'forward' and lh.actor_id <> @me)
            """;
        var forwarded = run is null
            ? await db.Query<TaskRow>(sql, new { id = inst.Id, me = u.Id }, ct)
            : await run.C.QueryAsync<TaskRow>(run.Tx.Cmd(sql, new { id = inst.Id, me = u.Id }, ct));
        foreach (var t in forwarded.ToList())
        {
            if (await ActingFor(who, t, p, ct) is null) continue;
            if (run is null) await db.Exec(OpenedSql, new { taskId = t.Id, me = u.Id }, ct);
            else await run.C.ExecuteAsync(run.Tx.Cmd(OpenedSql, new { taskId = t.Id, me = u.Id }, ct));
        }
    }

    /// <summary>What a forward replaces, kept with it so a recall can put it back.</summary>
    private static JsonObject HolderState(TaskRow t) => new()
    {
        ["assigneeId"] = t.AssigneeId?.ToString(),
        ["claimedAt"] = t.ClaimedAt?.ToString("O"),
        ["delegatedFrom"] = t.DelegatedFrom?.ToString(),
        ["candidateUsers"] = new JsonArray(t.CandidateUsers.Select(x => (JsonNode?)x.ToString()).ToArray()),
        ["candidateGroups"] = new JsonArray(t.CandidateGroups.Select(x => (JsonNode?)x.ToString()).ToArray()),
        ["candidateUnits"] = new JsonArray(t.CandidateUnits.Select(x => (JsonNode?)x.ToString()).ToArray()),
        ["candidateRoles"] = t.CandidateRoles?.DeepClone(),
        ["candidateRoleKeys"] = new JsonArray(t.CandidateRoleKeys.Select(x => (JsonNode?)x).ToArray()),
    };

    private static Guid[] Ids(JsonNode? list) => list is JsonArray a ? a.Select(x => x.G()).Where(x => x is not null).Select(x => x!.Value).ToArray() : [];

    /// <summary>
    /// The forwarder takes a forward back («بازپس‌گیری») while nobody it went to has opened, acted on or claimed the task, nor
    /// read or written in its case (<see cref="MarkCaseOpened"/>), and nobody has changed its holder since: the holders before
    /// the forward get it again; the receiver is told, and leaves the case when the forward brought them into it.
    /// </summary>
    public Task Recall(UserContext who, Guid taskId, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var me = who.Require().Id;
        var last = await run.C.QueryFirstOrDefaultAsync<(string? Action, Guid? ActorId, string? Data)>(run.Tx.Cmd(
            $"select lh.action, lh.actor_id, lh.data::text from bpm.tasks t cross join lateral ({LastHandoverSql("t")}) lh where t.id = @id", new { id = task.Id }, ct));
        if (last.Action != "forward" || last.ActorId != me)
            throw ApiException.Forbidden("فقط کسی که کار را ارجاع داده، آن هم پیش از هر واگذاری دیگری، می‌تواند ارجاع را پس بگیرد.");
        var forward = last.Data is null ? null : JsonNode.Parse(last.Data) as JsonObject;
        if (forward?["before"] is not JsonObject before)
            throw ApiException.Conflict("این ارجاع پیش از امکان بازپس‌گیری ثبت شده است و پس گرفته نمی‌شود.", "not_recallable");
        var opened = await run.C.ExecuteScalarAsync<DateTime?>(run.Tx.Cmd("select opened_at from bpm.tasks where id = @id", new { id = task.Id }, ct));
        var targetType = forward["targetType"].S() ?? "user";
        if (opened is not null || (targetType != "user" && task.AssigneeId is not null))
            throw ApiException.Conflict("گیرنده کار یا پروندهٔ آن را باز کرده، روی آن اقدامی کرده یا کار را برداشته است؛ ارجاع دیگر پس گرفته نمی‌شود.", "opened");
        var assignee = before["assigneeId"].G();
        if (assignee is { } back)
        {
            var name = await UserName(run, back, ct);
            if (await MakerCheckerBlocks(run, inst, task, back, ct))
                throw new ApiException(403, "maker_checker", $"طبق اصل چهار چشم «{name}» نمی‌تواند این مرحله را انجام دهد.");
        }
        DateTime? claimedAt = before["claimedAt"].S() is { } c && DateTime.TryParse(c, null, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at.ToUniversalTime() : null;
        await run.C.ExecuteAsync(run.Tx.Cmd("""
            update bpm.tasks set assignee_id = @assignee, claimed_at = @claimedAt, delegated_from = @delegatedFrom, candidate_users = @users,
              candidate_groups = @groups, candidate_units = @units, candidate_roles = @roles, candidate_role_keys = @roleKeys,
              opened_at = null, opened_by = null, updated_at = now()
            where id = @id
            """, new
        {
            id = task.Id, assignee, claimedAt, delegatedFrom = before["delegatedFrom"].G(), users = Ids(before["candidateUsers"]),
            groups = Ids(before["candidateGroups"]), units = Ids(before["candidateUnits"]), roles = new Jsonb(before["candidateRoles"]?.DeepClone()),
            roleKeys = (before["candidateRoleKeys"] as JsonArray)?.Select(x => x.S()).Where(x => x is not null).Select(x => x!).ToArray() ?? [],
        }, ct));
        // the receivers' kartables lose it, the restored holders' get it back
        await AffectCandidates(run, task, ct);
        var after = await LoadTask(run.Tx, task.Id, ct);
        await AffectCandidates(run, after, ct);
        var targetName = forward["targetName"].S();
        if (task.AssigneeId is { } receiver && receiver != me)
        {
            // a receiver the forward brought into the case leaves it (unless another of its steps is or was theirs): the case
            // page, the task page, the printout and the case lists are no longer theirs — a queue's members lose it with the task
            var left = targetType == "user" && before["receiverJoined"].B()
                && await run.C.ExecuteAsync(run.Tx.Cmd("""
                    delete from bpm.participants where instance_id = @i and user_id = @receiver and role = 'assignee'
                      and not exists (select 1 from bpm.tasks t where t.instance_id = @i and t.id <> @id
                                        and @receiver in (t.assignee_id, t.delegated_from, t.completed_by, t.on_behalf_of))
                    """, new { i = inst.Row.Id, receiver, id = task.Id }, ct)) > 0;
            await run.Notify(receiver, "task.recalled", $"ارجاع پس گرفته شد: {task.Name}", ProcessText.Case(inst.Row.Number),
                left ? "/kartable" : $"/instances/{inst.Row.Id}", inst.Row.Id, task.Id);
        }
        await run.TaskAction(inst.Row.Id, task.Id, "recall", me, null, targetType == "user" ? task.AssigneeId : null, null,
            new JsonObject { ["targetType"] = targetType, ["targetName"] = targetName });
        run.Affect(me, inst.Row.Id, task.Id);
        await audit.Write(who, "process.task_recalled", "task", task.Id.ToString(), new { from = targetName, type = targetType, instance = inst.Row.Number },
            inst.Process.WorkspaceId, run.Tx, ct);
    }, ct);
}
