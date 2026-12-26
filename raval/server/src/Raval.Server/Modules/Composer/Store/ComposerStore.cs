using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Store;

/// <summary>Where a composition is (bpm.compositions.status, docs/spec/COMPOSER.md §5).</summary>
public static class CompositionStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    /// <summary>Built, but a required question waits for the person's answer.</summary>
    public const string Questions = "questions";
    /// <summary>Built: the preview can be created (unless it shows errors).</summary>
    public const string Ready = "ready";
    public const string Failed = "failed";
    public const string Committed = "committed";
    public const string Cancelled = "cancelled";

    /// <summary>The job is working on it (or about to): its stages may still change the row.</summary>
    public static bool InProgress(string status) => status is Queued or Running;
}

/// <summary>A row of bpm.compositions.</summary>
public sealed class CompositionRow
{
    public Guid Id { get; set; }
    public Guid OwnerId { get; set; }
    public Guid WorkspaceId { get; set; }
    public string Status { get; set; } = CompositionStatus.Queued;
    public string? Stage { get; set; }
    public string Description { get; set; } = "";
    public string? Name { get; set; }
    public JsonNode? Answers { get; set; }
    public JsonNode? State { get; set; }
    public JsonNode? Preview { get; set; }
    public string? Error { get; set; }
    public bool AiUsed { get; set; }
    public Guid? ProcessId { get; set; }
    public Guid[]? FormIds { get; set; }
    public Guid? JobId { get; set; }
    public string? Ip { get; set; }
    public string? UserAgent { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CommittedAt { get; set; }

    public const string Columns =
        "id, owner_id, workspace_id, status, stage, description, name, answers, state, preview, error, ai_used, process_id, form_ids, job_id, ip, user_agent, created_at, updated_at, committed_at";

    /// <summary>The stage machine's state (an empty one for a row the job has not reached yet).</summary>
    public ComposerState ReadState() => ComposerJson.FromNode<ComposerState>(State) ?? new ComposerState();

    public List<ComposerAnswer> ReadAnswers() => ComposerJson.FromNode<List<ComposerAnswer>>(Answers) ?? [];

    /// <summary>The compiled preview, when a compile has run.</summary>
    public Composition? ReadPreview() => ComposerJson.FromNode<Composition>(Preview);
}

/// <summary>A line of the person's list of compositions.</summary>
public sealed class CompositionSummary
{
    /// <summary>How much of the description a nameless composition shows in the list.</summary>
    public const int ExcerptLength = 120;

    public Guid Id { get; set; }
    public string? Name { get; set; }
    public string Excerpt { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Stage { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public Guid? ProcessId { get; set; }
}

/// <summary>
/// What the stage machine keeps between runs (bpm.compositions.state, serialised with <see cref="ComposerJson.Options"/>):
/// what the gather stage found, the plan as the agents (or the sentences) made it, each agent's last answer — the base a
/// repair or a new instruction sends back to it —, the person's instructions, the repair and review rounds and the notes
/// the page shows. Nothing here is a record's value.
/// </summary>
public sealed class ComposerState
{
    /// <summary>A stamp of the catalog the hints were taken from: a later stage that finds another refreshes them.</summary>
    public string? CatalogStamp { get; set; }
    /// <summary>Hints for the process agent (roles, groups, units, skills, processes), most relevant first, one per line.</summary>
    public string? StructureHints { get; set; }
    /// <summary>Hints for the form agent (known fields, forms, lists), most relevant first, one per line.</summary>
    public string? FormHints { get; set; }

    public ComposerPlan? Plan { get; set; }
    /// <summary>The process agent's last answer as parsed (ids made unique, kinds mapped).</summary>
    public JsonObject? StructureJson { get; set; }
    /// <summary>The form agent's last answer as parsed.</summary>
    public JsonObject? FormsJson { get; set; }

    /// <summary>The person's instructions after the description, in order («مرحلهٔ حقوقی را هم اضافه کن»).</summary>
    public List<string> Instructions { get; set; } = [];
    /// <summary>Repair rounds run since the last instruction (at most <c>ComposerStages.MaxRepairRounds</c>); the review's
    /// extra round is not counted.</summary>
    public int RepairRounds { get; set; }
    /// <summary>Repair calls made since the last instruction (both kinds of round): whether the page shows repair as done.</summary>
    public int RepairCalls { get; set; }
    /// <summary>The agent calls left in the current repair round, one per run.</summary>
    public List<RepairTask> Repairs { get; set; } = [];
    public bool Reviewed { get; set; }
    /// <summary>The critic's issues that were not sent back (info notes of the preview).</summary>
    public List<ComposerIssue> ReviewNotes { get; set; } = [];

    /// <summary>A description too long for one call goes to the agent in these parts, one per run of the job (never cut);
    /// <see cref="Part"/> is the next one to send, <see cref="Draft"/> holds what the earlier parts made (its steps in the
    /// structure stage, its forms in the forms stage). Empty when the stage needs one call.</summary>
    public List<string> Parts { get; set; } = [];
    public int Part { get; set; }
    public ComposerPlan? Draft { get; set; }
    /// <summary>A part of the forms stage was answered by the model (its forms then wait for the compiler and the repair
    /// round; forms made from sentences alone get what the steps need at once).</summary>
    public bool FormsByModel { get; set; }

    /// <summary>The code already gave a field to what the steps enter and the conditions compare when the model could not
    /// repair it (no model, or no repair round left): done once per run of the pipeline.</summary>
    public bool GapsFilled { get; set; }

    /// <summary>The plan is the one the rules read from the person's words (<c>Reading.ComposerReader</c>), with its forms: no
    /// agent made it, and a new instruction is read with the description again.</summary>
    public bool FromText { get; set; }
    /// <summary>The description says nothing about what whoever starts enters: the forms stage proposes something.</summary>
    public bool NoStartFields { get; set; }
    /// <summary>What was proposed where the description leaves something open (a name, what whoever starts enters): it is read with the later
    /// instructions as if it had been said, so that they take fields of it away or add to it, and the model is not asked for it again.</summary>
    public ProposedStart? Proposed { get; set; }
    /// <summary>The model made one of the parts in <see cref="Draft"/>, and what is to be told of them if that plan is kept.</summary>
    public bool PartsByModel { get; set; }
    public List<string> PartNotes { get; set; } = [];
    /// <summary>The model was asked about the description and the rules' plan fitted it better: it is not asked again for later
    /// instructions the rules can follow.</summary>
    public bool Weighed { get; set; }
    /// <summary>The person's own words each step of a plan the rules read comes from (<c>Reading.SaidIn</c>); empty for a model's plan, whose steps are looked for
    /// in the text when it is compiled.</summary>
    public Dictionary<string, string> Quotes { get; set; } = [];
    /// <summary>The ids of the steps by where the text says them: they stay when an instruction adds or removes others, so
    /// the answers keep belonging to them.</summary>
    public Dictionary<string, string> StepIds { get; set; } = [];

    /// <summary>The model cannot be used any more in this run of the pipeline (unavailable, or the setting turned off): the
    /// remaining stages use the sentences of the description and skip repair and review.</summary>
    public bool NoAi { get; set; }
    /// <summary>The pipeline was restarted by answers alone: it compiles and finishes, with no AI.</summary>
    public bool AnswersOnly { get; set; }
    /// <summary>What the page tells the person about how the draft was made (Persian, each once).</summary>
    public List<string> Notes { get; set; } = [];
    /// <summary>Why the job waits right now («صف هوش مصنوعی پر است…»), until the stage goes on.</summary>
    public string? StatusLine { get; set; }
    /// <summary>The stage that failed: a retry resumes there.</summary>
    public string? FailedStage { get; set; }

    public void Note(string text)
    {
        if (!Notes.Contains(text)) Notes.Add(text);
    }
}

/// <summary>A name for the process and the fields of its start form that the text does not say.</summary>
public sealed class ProposedStart
{
    public string? Name { get; set; }
    public List<PlanField> Fields { get; set; } = [];
    /// <summary>The model proposed them (else «شرح درخواست» alone stands there).</summary>
    public bool ByModel { get; set; }
}

/// <summary>One agent call of a repair round: which agent, and the Persian issues (or, in the review's round, the critic's
/// issue and fix) it is asked to settle.</summary>
public sealed class RepairTask
{
    /// <summary><c>ComposerStages.Structure</c> (the process agent) or <c>ComposerStages.Forms</c> (the form agent).</summary>
    public string Agent { get; set; } = "";
    public List<string> Issues { get; set; } = [];
    /// <summary>The round the critic's high issues asked for.</summary>
    public bool Review { get; set; }
}

/// <summary>
/// bpm.compositions: only the owner reads or acts on a composition — everyone else is told it does not exist,
/// administrators included, because it holds the owner's description. Every write the job makes names the job and the
/// statuses it may change, so a cancelled composition or one restarted under a new job is never written over by a run
/// that was already in flight.
/// </summary>
public sealed class ComposerStore(Db db)
{
    /// <summary>The composition, whoever owns it (the job's and the cleanup's read).</summary>
    public Task<CompositionRow?> Find(Guid id, CancellationToken ct = default) =>
        db.One<CompositionRow>($"select {CompositionRow.Columns} from bpm.compositions where id = @id", new { id }, ct);

    /// <summary>The person's own composition; anyone else's is not found.</summary>
    public async Task<CompositionRow> Own(UserContext who, Guid id, CancellationToken ct = default)
    {
        var me = who.Require().Id;
        var row = await Find(id, ct);
        if (row is null || row.OwnerId != me) throw ApiException.NotFound("پیش‌نویس ساخت فرایند پیدا نشد.");
        return row;
    }

    /// <summary>The person's latest compositions, newest first, without their plans and previews (a list reads only what
    /// it shows): the name the person gave, else the one the composer made, else the description's beginning.</summary>
    public async Task<List<CompositionSummary>> Recent(Guid ownerId, int count, CancellationToken ct = default) =>
        (await db.Query<CompositionSummary>("""
            select id, coalesce(nullif(btrim(name), ''), nullif(btrim(preview->>'name'), ''), nullif(btrim(state #>> '{plan,name}'), '')) as name,
                   left(description, @excerpt) as excerpt, status, stage, created_at, updated_at, process_id
            from bpm.compositions
            where owner_id = @ownerId order by created_at desc, id desc limit @count
            """, new { ownerId, count, excerpt = CompositionSummary.ExcerptLength }, ct)).ToList();

    public async Task Insert(NpgsqlTransaction tx, CompositionRow row, CancellationToken ct)
    {
        await tx.Connection!.ExecuteAsync(tx.Cmd("""
            insert into bpm.compositions (id, owner_id, workspace_id, status, stage, description, name, answers, state, job_id, ip, user_agent)
            values (@Id, @OwnerId, @WorkspaceId, @Status, @Stage, @Description, @Name, '[]'::jsonb, @state, @JobId, @Ip, @UserAgent)
            """, new
        {
            row.Id, row.OwnerId, row.WorkspaceId, row.Status, row.Stage, row.Description, row.Name,
            state = new Jsonb(ComposerJson.ToNode(row.ReadState())), row.JobId, row.Ip, row.UserAgent,
        }, ct));
    }

    /// <summary>
    /// Saves what a run of the job did: its status (running, or where it ended), the next stage, the state, the preview
    /// when a compile made one, whether a model answered and the error. Only while the row is still this job's and still
    /// in progress; false when it is not (cancelled, or restarted under another job): the run then stops.
    /// </summary>
    public async Task<bool> SaveRun(Guid id, Guid jobId, string status, string? stage, ComposerState state, CancellationToken ct,
        JsonNode? preview = null, bool aiUsed = false, string? error = null)
    {
        var n = await db.Exec("""
            update bpm.compositions set status = @status, stage = @stage, state = @state,
                   preview = case when @setPreview then @preview else preview end,
                   ai_used = ai_used or @aiUsed, error = @error, updated_at = now()
            where id = @id and job_id = @jobId and status in ('queued', 'running')
            """, new
        {
            id, jobId, status, stage, state = new Jsonb(ComposerJson.ToNode(state)), setPreview = preview is not null,
            preview = new Jsonb(preview), aiUsed, error,
        }, ct);
        return n == 1;
    }

    /// <summary>
    /// Queues the composition again under a new job (answers, an instruction, a retry) when its status is one of
    /// <paramref name="from"/> and no commit holds it (a commit whose server stopped holds it for <see cref="CommitHold"/>);
    /// inside the transaction that queued the job, so the job exists only if this succeeds. False when the status moved on
    /// meanwhile.
    /// </summary>
    public async Task<bool> Requeue(NpgsqlTransaction tx, CompositionRow row, string[] from, string stage, ComposerState state,
        List<ComposerAnswer> answers, Guid jobId, UserContext who, CancellationToken ct)
    {
        var n = await tx.Connection!.ExecuteAsync(tx.Cmd("""
            update bpm.compositions set status = 'queued', stage = @stage, state = @state, answers = @answers, error = null,
                   job_id = @jobId, ip = @ip, user_agent = @ua, updated_at = now()
            where id = @id and owner_id = @owner and status = any(@from)
              and (stage is distinct from @commit or updated_at < now() - @hold)
            """, new
        {
            id = row.Id, owner = row.OwnerId, from, stage, state = new Jsonb(ComposerJson.ToNode(state)),
            answers = new Jsonb(ComposerJson.ToNode(answers)), jobId, ip = who.Ip, ua = who.UserAgent, commit = CommitStage, hold = CommitHold,
        }, ct));
        return n == 1;
    }

    /// <summary>Marks a composition in progress cancelled, inside the transaction that audits it; the job it had (cancelled
    /// by the caller once this commits). Not cancelled when it was no longer in progress.</summary>
    public async Task<(bool Cancelled, Guid? JobId)> Cancel(NpgsqlTransaction tx, Guid id, Guid ownerId, CancellationToken ct)
    {
        var row = await tx.Connection!.QuerySingleOrDefaultAsync<CancelRow>(tx.Cmd("""
            update bpm.compositions set status = 'cancelled', updated_at = now()
            where id = @id and owner_id = @ownerId and status in ('queued', 'running')
            returning job_id
            """, new { id, ownerId }, ct));
        return row is null ? (false, null) : (true, row.JobId);
    }

    private sealed class CancelRow
    {
        public Guid? JobId { get; set; }
    }

    /// <summary>Ends a composition the job left (failed for good, its owner gone): only while it is still this job's.</summary>
    public Task<int> Fail(Guid id, Guid? jobId, string? stage, ComposerState state, string error, CancellationToken ct) =>
        db.Exec("""
            update bpm.compositions set status = 'failed', stage = @stage, state = @state, error = @error, updated_at = now()
            where id = @id and status in ('queued', 'running') and job_id is not distinct from @jobId
            """, new { id, jobId, stage, state = new Jsonb(ComposerJson.ToNode(state)), error }, ct);

    /// <summary>
    /// The person's compositions in progress (all, or the one <paramref name="id"/> names) whose job is no longer queued or
    /// running — it ended without finishing them (it died on its last attempt, or an operator took it off the queue): they
    /// are failed at the stage they had reached, so the page offers a retry that resumes there. Returns the ones it ended.
    /// </summary>
    public async Task<List<SettledRow>> SettleStopped(Guid ownerId, string error, CancellationToken ct, Guid? id = null) =>
        (await db.Query<SettledRow>("""
            update bpm.compositions c
               set status = 'failed', error = @error, updated_at = now(),
                   state = jsonb_set(c.state, '{failedStage}', to_jsonb(coalesce(c.stage, 'gather')), true)
            where c.owner_id = @ownerId and (@id::uuid is null or c.id = @id) and c.status in ('queued', 'running')
              and not exists (select 1 from core.jobs j where j.id = c.job_id and j.status in ('queued', 'running'))
            returning c.id, c.stage
            """, new { ownerId, error, id }, ct)).ToList();

    public sealed class SettledRow
    {
        public Guid Id { get; set; }
        public string? Stage { get; set; }
    }

    // ------------------------------------------------------------------------------------------ commit

    /// <summary>The stage that marks a composition a commit is creating (so a second click, answers or a retry wait for it).</summary>
    public const string CommitStage = "commit";

    /// <summary>How long a commit holds a composition: one whose server stopped in the middle is free again after this.</summary>
    public static readonly TimeSpan CommitHold = TimeSpan.FromMinutes(15);

    /// <summary>Takes a ready composition for a commit; false when it is not ready or another commit holds it.</summary>
    public async Task<bool> ClaimCommit(Guid id, Guid ownerId, CancellationToken ct) =>
        await db.Exec("""
            update bpm.compositions set stage = @commit, updated_at = now()
            where id = @id and owner_id = @ownerId and status = 'ready'
              and (stage is distinct from @commit or updated_at < now() - @hold)
            """, new { id, ownerId, commit = CommitStage, hold = CommitHold }, ct) == 1;

    /// <summary>Gives the composition back after a commit that created nothing (or undid what it created), with the
    /// preview the commit compiled when it has one and the status that preview calls for.</summary>
    public Task<int> ReleaseCommit(Guid id, string status, JsonNode? preview, CancellationToken ct) =>
        db.Exec("""
            update bpm.compositions set stage = 'done', status = @status, preview = coalesce(@preview, preview), updated_at = now()
            where id = @id and stage = @commit and status = 'ready'
            """, new { id, status, preview = new Jsonb(preview), commit = CommitStage }, ct);

    /// <summary>Records the commit, inside the transaction that audits it.</summary>
    public async Task<bool> Committed(NpgsqlTransaction tx, Guid id, Guid processId, Guid[] formIds, JsonNode preview, CancellationToken ct) =>
        await tx.Connection!.ExecuteAsync(tx.Cmd("""
            update bpm.compositions set status = 'committed', stage = 'done', process_id = @processId, form_ids = @formIds,
                   preview = @preview, committed_at = now(), updated_at = now()
            where id = @id and stage = @commit and status = 'ready'
            """, new { id, processId, formIds, preview = new Jsonb(preview), commit = CommitStage }, ct)) == 1;

    // ------------------------------------------------------------------------------------------ retention

    /// <summary>Compositions kept: older ones that are not being worked on are deleted by the daily cleanup.</summary>
    public const int KeepDays = 30;

    public Task<int> DeleteOld(CancellationToken ct) =>
        db.Exec("""
            delete from bpm.compositions
            where created_at < now() - make_interval(days => @days) and status not in ('queued', 'running')
            """, new { days = KeepDays }, ct);
}
