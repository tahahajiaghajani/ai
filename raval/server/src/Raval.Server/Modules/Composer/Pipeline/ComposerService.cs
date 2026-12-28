using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Store;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Composer.Pipeline;

public sealed record ComposeRequest(Guid? WorkspaceId, string? Description, string? Name);
public sealed record ComposeAnswer(string? QuestionId, string? Value);
public sealed record ComposeAnswersRequest(List<ComposeAnswer>? Answers, string? Instruction);

/// <summary>
/// The person's side of the composer (docs/spec/COMPOSER.md §6): start, list, read, answer, instruct, retry and cancel.
/// Only the owner ever sees a composition (anyone else is told it does not exist), only in a session of their own (a
/// token never composes: it is a person's work at a screen, and it creates forms), and whatever queues work again asks
/// the rights of the start again — design of processes and of forms in a workspace that is not archived.
/// </summary>
public sealed class ComposerService(Db db, ComposerStore store, JobQueue queue, SettingsService settings, AccessService access,
    AuditService audit, LiveEvents live, ILogger<ComposerService> log)
{
    /// <summary>The live event of every change of a composition's status, to its owner: <c>{id, status, stage}</c>.</summary>
    public const string LiveEvent = "composer.updated";

    public const int MinDescription = 20;
    public const int MaxDescription = 8000;
    public const int MaxName = 200;
    public const int MaxInstruction = 2000;
    /// <summary>Most instructions a composition keeps, and their characters in all: every reading reads each of them with the description.</summary>
    public const int MaxInstructions = 20;
    public const int MaxInstructionsLength = 8000;
    public const int MaxAnswers = 100;
    public const int MaxAnswer = 1000;
    public const int MaxQuestionId = 200;
    /// <summary>How many compositions the person's list shows.</summary>
    public const int Listed = 20;

    /// <summary>Why a composition whose job ended without finishing it is failed (the page offers «تلاش دوباره»).</summary>
    public const string Stopped = "ساخت فرایند ناتمام ماند؛ «تلاش دوباره» آن را از همان مرحله ادامه می‌دهد.";

    /// <summary>Every endpoint of the composer refuses an API token (403 <c>session_required</c>).</summary>
    public static void RequireSession(UserContext who)
    {
        if (who.Require().IsApiToken)
            throw new ApiException(403, "session_required", "ساخت فرایند با هوش مصنوعی کار خود شخص در نشست اوست؛ توکن API آن را انجام نمی‌دهد.");
    }

    // ================================================================== start

    public async Task<Guid> Start(UserContext who, ComposeRequest input, CancellationToken ct)
    {
        RequireSession(who);
        var me = who.Require().Id;
        if (!(await settings.Get<ProcessSettings>(ct)).AiComposer)
            throw ApiException.BadRequest("ساخت کامل فرایند با هوش مصنوعی در تنظیمات فرایندها خاموش است.", "composer_disabled");
        var description = (input.Description ?? "").Trim();
        var name = string.IsNullOrWhiteSpace(input.Name) ? null : input.Name.Trim();
        var errors = new Dictionary<string, string[]>();
        if (input.WorkspaceId is null || input.WorkspaceId == Guid.Empty) errors["workspaceId"] = ["فضای کاری را انتخاب کنید."];
        if (description.Length < MinDescription) errors["description"] = [$"شرح فرایند دست‌کم {Fa(MinDescription)} نویسه باشد."];
        else if (description.Length > MaxDescription) errors["description"] = [$"شرح فرایند حداکثر {Fa(MaxDescription)} نویسه باشد."];
        if (name is { Length: > MaxName }) errors["name"] = [$"نام فرایند حداکثر {Fa(MaxName)} نویسه باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);

        var ws = await Workspace(who, input.WorkspaceId!.Value, ct);
        var row = new CompositionRow
        {
            Id = Uuid7.New(), OwnerId = me, WorkspaceId = ws.Id, Status = CompositionStatus.Queued, Stage = ComposerStages.Gather,
            Description = description, Name = name, Ip = who.Ip, UserAgent = who.UserAgent,
        };
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, ws.Id, ct);
            row.JobId = await Enqueue(row.Id, ComposerStages.Gather, me, tx, ct);
            await store.Insert(tx, row, ct);
            await audit.Write(who, "composer.started", "composition", row.Id.ToString(),
                new { length = description.Length, workspaceId = ws.Id, workspace = ws.Name, named = name is not null }, ws.Id, tx, ct);
        }, ct);
        await Tell(me, row.Id, CompositionStatus.Queued, ComposerStages.Gather);
        return row.Id;
    }

    /// <summary>The job of a composition's next run, asked for by the person now: refused when their backlog or the lane's is
    /// full (429 <c>queue_full</c>), inside the transaction that records the composition's new status.</summary>
    private Task<Guid> Enqueue(Guid compositionId, string stage, Guid ownerId, Npgsql.NpgsqlTransaction tx, CancellationToken ct) =>
        queue.Enqueue(Lanes.Ai, ComposeJob.KindName, new JsonObject { ["compositionId"] = compositionId.ToString(), ["stage"] = stage },
            new EnqueueOptions(OwnerId: ownerId, Admit: true), tx, ct);

    // ================================================================== read

    /// <summary>The person's latest compositions. Those whose job ended without finishing them are failed first, so the
    /// list never shows a composition «running» that nothing works on.</summary>
    public async Task<List<object>> List(UserContext who, CancellationToken ct)
    {
        RequireSession(who);
        var me = who.Require().Id;
        await Settle(me, null, ct);
        var rows = await store.Recent(me, Listed, ct);
        return rows.Select(r => (object)new
        {
            r.Id, name = r.Name ?? Excerpt(r.Excerpt), named = r.Name is not null, r.Status, r.Stage, stageLabel = ComposerStages.Label(r.Stage),
            r.CreatedAt, r.UpdatedAt, r.ProcessId,
        }).ToList();
    }

    public async Task<object> View(UserContext who, Guid id, CancellationToken ct)
    {
        RequireSession(who);
        var row = await store.Own(who, id, ct);
        if (CompositionStatus.InProgress(row.Status) && await Settle(row.OwnerId, row.Id, ct) > 0) row = await store.Own(who, id, ct);
        var state = row.ReadState();
        var preview = row.ReadPreview();
        return new
        {
            row.Id, row.Status, row.Stage, stageLabel = ComposerStages.Label(row.Stage), stages = ComposerStages.States(row, state),
            row.WorkspaceId, name = DisplayName(row, preview, state), named = !string.IsNullOrWhiteSpace(row.Name), row.Description, row.AiUsed, notes = state.Notes, statusLine = state.StatusLine, instructions = state.Instructions,
            row.Error, preview = row.Preview, row.ProcessId, formIds = row.FormIds ?? [], row.CreatedAt, row.UpdatedAt, row.CommittedAt,
        };
    }

    /// <summary>The name the person gave, else the one the composer made.</summary>
    private static string? DisplayName(CompositionRow row, Composition? preview, ComposerState state)
    {
        if (!string.IsNullOrWhiteSpace(row.Name)) return row.Name.Trim();
        if (!string.IsNullOrWhiteSpace(preview?.Name)) return preview.Name.Trim();
        return string.IsNullOrWhiteSpace(state.Plan?.Name) ? null : state.Plan.Name.Trim();
    }

    /// <summary>Fails the person's compositions whose job ended without finishing them (all, or one), and tells the page.</summary>
    private async Task<int> Settle(Guid ownerId, Guid? id, CancellationToken ct)
    {
        var settled = await store.SettleStopped(ownerId, Stopped, ct, id);
        foreach (var s in settled) await Tell(ownerId, s.Id, CompositionStatus.Failed, s.Stage);
        return settled.Count;
    }

    // ================================================================== answers and instructions

    /// <summary>
    /// The person's answers to the questions, and optionally an instruction (docs/spec/COMPOSER.md §2): answers alone
    /// compile again, with no model; an instruction is kept after the earlier ones and the composition is made again from
    /// the structure stage (the earlier answers stay: question ids are stable across compilations of the same plan).
    /// </summary>
    public async Task Answers(UserContext who, Guid id, ComposeAnswersRequest input, CancellationToken ct)
    {
        RequireSession(who);
        var me = who.Require().Id;
        var row = await store.Own(who, id, ct);
        var instruction = string.IsNullOrWhiteSpace(input.Instruction) ? null : input.Instruction.Trim();
        var given = input.Answers ?? [];
        var errors = new Dictionary<string, string[]>();
        if (given.Count > MaxAnswers) errors["answers"] = [$"حداکثر {Fa(MaxAnswers)} پاسخ در یک بار فرستاده می‌شود."];
        else if (given.Any(a => string.IsNullOrWhiteSpace(a.QuestionId) || a.QuestionId.Length > MaxQuestionId))
            errors["answers"] = ["پرسشِ هر پاسخ باید مشخص باشد."];
        else if (given.Any(a => (a.Value ?? "").Trim().Length > MaxAnswer)) errors["answers"] = [$"هر پاسخ حداکثر {Fa(MaxAnswer)} نویسه باشد."];
        if (instruction is { Length: > MaxInstruction }) errors["instruction"] = [$"توضیح حداکثر {Fa(MaxInstruction)} نویسه باشد."];
        if (given.Count == 0 && instruction is null) errors["answers"] = ["پاسخ پرسش‌ها یا توضیحی برای اصلاح لازم است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (row.Status is not (CompositionStatus.Questions or CompositionStatus.Ready or CompositionStatus.Failed) || Committing(row))
            throw NotNow(row);
        var ws = await Workspace(who, row.WorkspaceId, ct);

        // the latest answer of each question; an empty one takes the earlier answer back
        var state = row.ReadState();
        if (instruction is not null && (state.Instructions.Count >= MaxInstructions || state.Instructions.Sum(x => x.Length) + instruction.Length > MaxInstructionsLength))
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["instruction"] = [$"بیش از {Fa(MaxInstructions)} توضیح یا روی هم بیش از {Fa(MaxInstructionsLength)} نویسه توضیح پذیرفته نمی‌شود؛ شرح را با این اصلاح‌ها از نو بنویسید و فرایند را دوباره بسازید."],
            });
        var steps = PlanParser.Flatten(state.Plan?.Steps ?? []).GroupBy(x => x.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var answers = row.ReadAnswers();
        foreach (var a in given)
        {
            var qid = a.QuestionId!.Trim();
            var value = (a.Value ?? "").Trim();
            answers.RemoveAll(x => x.QuestionId == qid);
            if (value.Length > 0) answers.Add(new ComposerAnswer { QuestionId = qid, Value = value, About = ComposerPipeline.Asked(qid, steps) });
        }

        string stage;
        if (instruction is not null)
        {
            state.Instructions.Add(instruction);
            Restart(state);
            stage = ComposerStages.Structure;
        }
        else if (state.Plan is null || row.Status == CompositionStatus.Failed
                 && state.FailedStage is ComposerStages.Gather or ComposerStages.Structure or ComposerStages.Forms)
        {
            // the plan was not made (or not made again after an instruction) when it failed: it goes on from there, and the
            // answers wait for the compile the stages reach
            stage = Resume(row, state);
            state.AnswersOnly = false;
        }
        else
        {
            state.AnswersOnly = true;
            state.FailedStage = null;
            state.StatusLine = null;
            stage = ComposerStages.Compile;
        }
        await Requeue(who, row, ws, [CompositionStatus.Questions, CompositionStatus.Ready, CompositionStatus.Failed], stage, state, answers,
            instruction is null ? "composer.answered" : "composer.revised",
            new { answers = given.Count, instruction = instruction?.Length, stage }, ct);
    }

    /// <summary>A new instruction makes the plan again: the rounds, the review, the parts and the notes of the earlier
    /// making start over; the model is asked again even if it was missing then.</summary>
    private static void Restart(ComposerState s)
    {
        s.RepairRounds = 0;
        s.RepairCalls = 0;
        s.Repairs = [];
        s.Reviewed = false;
        s.ReviewNotes = [];
        s.Parts = [];
        s.Part = 0;
        s.Draft = null;
        s.FormsByModel = false;
        s.GapsFilled = false;
        s.NoAi = false;
        s.AnswersOnly = false;
        s.Notes = [];
        s.StatusLine = null;
        s.FailedStage = null;
    }

    // ================================================================== retry

    /// <summary>A failed composition again, from the stage it failed at (the model is asked again even if it was missing).</summary>
    public async Task Retry(UserContext who, Guid id, CancellationToken ct)
    {
        RequireSession(who);
        var row = await store.Own(who, id, ct);
        if (row.Status != CompositionStatus.Failed)
            throw ApiException.Conflict("فقط پیش‌نویسی که ناتمام مانده است دوباره ساخته می‌شود.", "composer_state");
        var ws = await Workspace(who, row.WorkspaceId, ct);
        var state = row.ReadState();
        var stage = Resume(row, state);
        state.NoAi = false;
        await Requeue(who, row, ws, [CompositionStatus.Failed], stage, state, row.ReadAnswers(), "composer.retried", new { stage }, ct);
    }

    /// <summary>Where a failed composition goes on: the stage it failed at (a stage this server does not list, or the end,
    /// compiles what is there).</summary>
    private static string Resume(CompositionRow row, ComposerState state)
    {
        var stage = state.FailedStage ?? row.Stage ?? ComposerStages.Gather;
        state.FailedStage = null;
        state.StatusLine = null;
        return ComposerStages.Listed.Contains(stage) ? stage : ComposerStages.Compile;
    }

    private async Task Requeue(UserContext who, CompositionRow row, WorkspaceRow ws, string[] from, string stage, ComposerState state,
        List<ComposerAnswer> answers, string action, object details, CancellationToken ct)
    {
        await db.Tx(async (c, tx) =>
        {
            await WorkspaceGuard.RequireWritable(tx, ws.Id, ct);
            var jobId = await Enqueue(row.Id, stage, row.OwnerId, tx, ct);
            if (!await store.Requeue(tx, row, from, stage, state, answers, jobId, who, ct)) throw NotNow(row);
            await audit.Write(who, action, "composition", row.Id.ToString(), details, ws.Id, tx, ct);
        }, ct);
        await Tell(row.OwnerId, row.Id, CompositionStatus.Queued, stage);
    }

    // ================================================================== cancel

    /// <summary>Stops a composition in progress: it is cancelled and its job taken off the queue (a running one stops where
    /// it runs). Its owner may always cancel it, whatever rights they hold now.</summary>
    public async Task Cancel(UserContext who, Guid id, CancellationToken ct)
    {
        RequireSession(who);
        var row = await store.Own(who, id, ct);
        if (!CompositionStatus.InProgress(row.Status))
            throw ApiException.Conflict("فقط پیش‌نویسی که در حال ساخت است لغو می‌شود.", "composer_state");
        var (cancelled, jobId) = await db.Tx(async (c, tx) =>
        {
            var r = await store.Cancel(tx, row.Id, row.OwnerId, ct);
            if (r.Cancelled)
                await audit.Write(who, "composer.cancelled", "composition", row.Id.ToString(), new { stage = row.Stage }, row.WorkspaceId, tx, ct);
            return r;
        }, ct);
        if (!cancelled) throw ApiException.Conflict("ساخت این پیش‌نویس در این فاصله تمام شد یا متوقف شد.", "composer_state");
        if (jobId is { } job) await queue.Cancel(job, ct);
        await Tell(row.OwnerId, row.Id, CompositionStatus.Cancelled, row.Stage);
    }

    // ================================================================== shared

    public sealed class WorkspaceRow
    {
        public Guid Id { get; set; }
        public Guid SecurableId { get; set; }
        public string Name { get; set; } = "";
        public bool Archived { get; set; }
    }

    /// <summary>The workspace a composition is made in, when the person may still compose there: design of processes and
    /// of forms (composing creates both), and not archived.</summary>
    public async Task<WorkspaceRow> Workspace(UserContext who, Guid workspaceId, CancellationToken ct)
    {
        var ws = await db.One<WorkspaceRow>("select id, securable_id, name, archived_at is not null as archived from core.workspaces where id = @workspaceId",
            new { workspaceId }, ct) ?? throw ApiException.NotFound("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.DesignProcess, ct, "برای ساخت فرایند در این فضای کاری دسترسی طراحی فرایند لازم است.");
        await access.Demand(who, ws.SecurableId, Perm.ManageLists, ct, "برای ساخت فرم‌های فرایند در این فضای کاری دسترسی طراحی فرم لازم است.");
        if (ws.Archived) throw WorkspaceGuard.Refusal(ws.Name);
        return ws;
    }

    /// <summary>A commit is creating the composition's process and forms now (its hold not yet lapsed).</summary>
    public static bool Committing(CompositionRow row) =>
        row.Stage == ComposerStore.CommitStage && row.UpdatedAt > DateTime.UtcNow - ComposerStore.CommitHold;

    private static ApiException NotNow(CompositionRow row) => row.Status switch
    {
        CompositionStatus.Queued or CompositionStatus.Running => ApiException.Conflict("این پیش‌نویس در حال ساخت است؛ پس از پایان آن دوباره بفرستید.", "composer_state"),
        CompositionStatus.Committed => ApiException.Conflict("فرایند این پیش‌نویس پیش‌تر ساخته شده است.", "composer_state"),
        CompositionStatus.Cancelled => ApiException.Conflict("این پیش‌نویس لغو شده است.", "composer_state"),
        _ when Committing(row) => ApiException.Conflict("فرایند و فرم‌های این پیش‌نویس در حال ساخته‌شدن‌اند.", "composer_busy"),
        _ => ApiException.Conflict("وضعیت این پیش‌نویس در این فاصله تغییر کرد؛ صفحه را دوباره بارگذاری کنید.", "composer_state"),
    };

    /// <summary>The owner's page hears every change of status; best effort (the page also polls).</summary>
    public async Task Tell(Guid ownerId, Guid id, string status, string? stage)
    {
        try { await live.ToUser(ownerId, LiveEvent, new { id, status, stage }); }
        catch (Exception e) { log.LogDebug(e, "composer.updated not sent"); }
    }

    private static string Excerpt(string text)
    {
        var t = text.ReplaceLineEndings(" ").Trim();
        return t.Length < CompositionSummary.ExcerptLength ? t : t[..(CompositionSummary.ExcerptLength - 1)].TrimEnd() + "…";
    }

    private static string Fa(int n) => Core.Persian.PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
