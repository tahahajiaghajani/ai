using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Ai;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Composer.Catalog;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Store;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Composer.Pipeline;

/// <summary>The job of a composition (docs/spec/COMPOSER.md §2): one stage per run, in the ai lane, owned by the person.</summary>
public sealed class ComposeJob(ComposerPipeline pipeline) : IJobHandler
{
    public const string KindName = "process.compose";
    public string Kind => KindName;
    public string Lane => Lanes.Ai;
    /// <summary>Which composition and where it is: no description, plan or answer reaches the queue page.</summary>
    public IReadOnlyCollection<string> ShownFields => ["compositionId", "stage"];
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => pipeline.Run(job, ct);
}

/// <summary>
/// The composer's stage machine (docs/spec/COMPOSER.md §2). Each run of the job does one stage as the composition's owner
/// — every catalog, directory and compiler read is trimmed as that person, whose rights are asked again at every run —
/// saves the state and goes on (<see cref="JobOutcome.Continue"/>) or ends: a restart or a time limit loses one stage at
/// most. The model is never required: no model or the setting off builds from the description's sentences
/// (<see cref="HeuristicPlanner"/>), a busy queue waits and retries, an unusable answer falls back for that stage only,
/// and every write names the job so that a composition cancelled or restarted meanwhile is never written over.
/// </summary>
public sealed class ComposerPipeline(Db db, ComposerStore store, ComposerAgents agents, IComposerCatalog catalog, IComposerDirectory directory,
    IPlanCompiler compiler, IAiGateway ai, SettingsService settings, AccessService access, LiveEvents live, ILogger<ComposerPipeline> log)
{
    public const string BusyLine = "صف هوش مصنوعی پر است؛ کمی بعد ادامه می‌دهد";
    public const string PersonGone = "حساب سازندهٔ این پیش‌نویس دیگر فعال نیست.";
    public const string NoRights = "سازندهٔ این پیش‌نویس دیگر دسترسی طراحی فرایند و طراحی فرم را در این فضای کاری ندارد.";
    public const string WorkspaceGone = "فضای کاری این پیش‌نویس دیگر وجود ندارد.";
    public const string GapsNote = "اطلاعاتی که مراحل وارد می‌کنند یا شرط‌ها مقایسه می‌کنند و در فرمی نبودند، به فرم‌ها افزوده شدند.";
    public const string RepairTooLarge = "فرایند برای اصلاح خودکار با هوش مصنوعی بزرگ بود؛ ایرادهای مانده در پیش‌نمایش آمده‌اند.";
    public const string RepairFailed = "اصلاح خودکار یکی از ایرادها به نتیجه نرسید؛ ایرادهای مانده در پیش‌نمایش آمده‌اند.";
    public const string ReviewTooLong = "بازبینی نهایی انجام نشد: شرح و فرایند برای یک پرسش از هوش مصنوعی بلند بودند.";
    public const string ReviewFailed = "بازبینی نهایی هوش مصنوعی انجام نشد.";
    public const string StepsTooLong = "فهرست مراحل برای یک پرسش از هوش مصنوعی بلند بود؛ فرم‌ها از جمله‌های شرح ساخته شدند.";

    /// <summary>The issue code of the critic's notes in the preview.</summary>
    public const string ReviewCode = "review";

    private static string BadOutput(string stage) => $"پاسخ هوش مصنوعی برای «{ComposerStages.Label(stage)}» قابل استفاده نبود؛ این بخش از جمله‌های شرح ساخته شد.";
    private static string GaveUp(string stage) => $"هوش مصنوعی در این مدت برای «{ComposerStages.Label(stage)}» پاسخ نداد؛ این بخش از جمله‌های شرح ساخته شد.";

    /// <summary>Why a composition ended at a stage that kept failing (the page offers «تلاش دوباره»: it resumes there).</summary>
    public static string Unfinished(string? stage) =>
        $"ساخت فرایند در مرحلهٔ «{ComposerStages.Label(stage ?? ComposerStages.Gather)}» ناتمام ماند؛ «تلاش دوباره» آن را از همین مرحله ادامه می‌دهد.";

    // ================================================================== a run

    public async Task<JobOutcome> Run(JobContext job, CancellationToken ct)
    {
        var id = job.Get<Guid>("compositionId");
        var row = await store.Find(id, ct);
        // cancelled, finished, or restarted under another job meanwhile: nothing for this job to do
        if (row is null || !CompositionStatus.InProgress(row.Status) || row.JobId != job.Id) return Result(id, row?.Stage);
        var state = row.ReadState();
        var stage = row.Stage ?? ComposerStages.Gather;
        var who = await Person(row, ct);
        if (who is null) return await End(row, job.Id, stage, state, PersonGone, ct);
        if (await Refusal(who, row.WorkspaceId, ct) is { } refused) return await End(row, job.Id, stage, state, refused, ct);
        if (row.Status == CompositionStatus.Queued)
        {
            if (!await store.SaveRun(row.Id, job.Id, CompositionStatus.Running, stage, state, ct)) return Result(id, stage);
            row.Status = CompositionStatus.Running;
            await Tell(row, CompositionStatus.Running, stage);
        }
        var run = new Turn(row, state, who, job);
        Outcome o;
        try
        {
            o = stage switch
            {
                ComposerStages.Gather => await Gather(run, ct),
                ComposerStages.Structure => await Structure(run, ct),
                ComposerStages.Forms => await Forms(run, ct),
                ComposerStages.Repair => await Repair(run, ct),
                ComposerStages.Review => await Review(run, ct),
                // compile, and a stage this server does not know (written by a newer one): what is there is compiled
                _ => await Compile(run, ct),
            };
        }
        catch (ApiException e) when (e.Status is >= 400 and < 500 and not 429)
        {
            // the person's reads were refused (a right lost, the workspace archived meanwhile) or the plan cannot be compiled:
            // it ends with that reason, and a retry resumes here once it is settled
            log.LogInformation("composition {Id} stopped at {Stage}: {Message}", row.Id, stage, e.Message);
            return await End(row, job.Id, stage, state, e.Message, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException && job.Attempt >= job.MaxAttempts)
        {
            log.LogWarning(e, "composition {Id} failed at {Stage} on its last attempt", row.Id, stage);
            await End(row, job.Id, stage, state, Unfinished(stage), ct);
            throw;
        }
        if (o.Wait is { } wait)
        {
            // a busy AI queue: the page says why it waits, the run comes again (a failed attempt: the last falls back)
            state.StatusLine = BusyLine;
            if (!await store.SaveRun(row.Id, job.Id, CompositionStatus.Running, stage, state, ct)) return Result(id, stage);
            return JobOutcome.Retry(BusyLine, wait);
        }
        state.StatusLine = null;
        var preview = o.Preview is null ? null : ComposerJson.ToNode(o.Preview);
        if (!await store.SaveRun(row.Id, job.Id, o.Status, o.Next, state, ct, preview, run.AiUsed)) return Result(id, stage);
        await Tell(row, o.Status, o.Next);
        return o.Status == CompositionStatus.Running
            ? JobOutcome.Continue(TimeSpan.Zero, new JsonObject { ["compositionId"] = id.ToString(), ["stage"] = o.Next })
            : Result(id, o.Next);
    }

    private static JobOutcome Result(Guid id, string? stage) =>
        JobOutcome.Done(new JsonObject { ["compositionId"] = id.ToString(), ["stage"] = stage });

    /// <summary>What a run did: the status it leaves (running goes on at <see cref="Next"/>), the preview a compile made, or a
    /// wait for a busy AI queue.</summary>
    private sealed record Outcome(string Status, string Next, Composition? Preview = null, TimeSpan? Wait = null);

    private static Outcome Continue(string next, Composition? preview = null) => new(CompositionStatus.Running, next, preview);

    private static Outcome Waiting(TimeSpan wait) => new(CompositionStatus.Running, "", null, wait);

    private sealed class Turn(CompositionRow row, ComposerState state, UserContext who, JobContext job)
    {
        public CompositionRow Row { get; } = row;
        public ComposerState State { get; } = state;
        public UserContext Who { get; } = who;
        public JobContext Job { get; } = job;
        /// <summary>A model's answer was used in this run.</summary>
        public bool AiUsed { get; set; }
    }

    // ================================================================== gather

    private async Task<Outcome> Gather(Turn run, CancellationToken ct)
    {
        var snapshot = await catalog.Load(run.Who, run.Row.WorkspaceId, ct);
        // the hints only matter to the agents: without a model the sentences are read with the snapshot's roles
        if (await AiUsable(run, ct)) await Hints(run, snapshot, Stamp(snapshot), ct);
        else run.State.CatalogStamp = Stamp(snapshot);
        return Continue(ComposerStages.Structure);
    }

    /// <summary>The hints of the agents, for the description and the instructions, from this snapshot.</summary>
    private async Task Hints(Turn run, CatalogSnapshot snapshot, string stamp, CancellationToken ct)
    {
        var text = Text(run);
        var names = await directory.Hints(run.Who, text, 30, ct);
        run.State.StructureHints = CatalogHints.ForStructure(snapshot, names, text, ComposerAgents.HintChars);
        run.State.FormHints = CatalogHints.ForForms(snapshot, text, ComposerAgents.HintChars);
        run.State.CatalogStamp = stamp;
    }

    /// <summary>The hints again when the catalog the person may see changed since they were taken (a right lost or gained,
    /// a form published): the snapshot is loaded fresh by each stage that asks a model.</summary>
    private async Task Refresh(Turn run, CancellationToken ct)
    {
        var snapshot = await catalog.Load(run.Who, run.Row.WorkspaceId, ct);
        var stamp = Stamp(snapshot);
        if (stamp != run.State.CatalogStamp || run.State.StructureHints is null || run.State.FormHints is null)
            await Hints(run, snapshot, stamp, ct);
    }

    /// <summary>A stamp of what a snapshot holds (it has no version of its own).</summary>
    public static string Stamp(CatalogSnapshot snapshot) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ComposerJson.ToNode(snapshot)?.ToJsonString() ?? "")))[..16];

    private static string Text(Turn run) =>
        run.State.Instructions.Count == 0 ? run.Row.Description : run.Row.Description + "\n" + string.Join("\n", run.State.Instructions);

    // ================================================================== structure (the process agent)

    private async Task<Outcome> Structure(Turn run, CancellationToken ct)
    {
        var s = run.State;
        if (!await AiUsable(run, ct)) return await HeuristicStructure(run, HeuristicPlanner.Note, ct);
        await Refresh(run, ct);
        var budget = await Budget(ct);

        // a new instruction: the earlier answer revised, so the steps that stay keep their ids (and their answers)
        if (s.Parts.Count == 0 && s.Plan is not null && s.Instructions.Count > 0 && s.StructureJson is { } earlier
            && ComposerAgents.StructureRevision(earlier, run.Row.Description, s.Instructions, s.StructureHints, budget) is { } revision)
        {
            var revised = await Ask(run, ComposerStages.Structure, false, revision, ct);
            if (revised.Wait is { } w) return Waiting(w);
            if (revised.Json is not null && PlanParser.Structure(revised.Json) is { Steps.Count: > 0 } parsed)
            {
                UseStructure(run, parsed.Steps, parsed);
                return Continue(ComposerStages.Forms);
            }
            return await HeuristicStructure(run, Why(revised, ComposerStages.Structure), ct);
        }

        // the description, whole or in parts that each fit one call
        if (s.Parts.Count == 0)
        {
            var room = ComposerAgents.StructurePartTokens(s.Instructions, budget);
            if (!ComposerAgents.Roomy(room)) return await HeuristicStructure(run, HeuristicPlanner.Note, ct);
            s.Parts = ComposerAgents.Parts(run.Row.Description, room);
            s.Part = 0;
            s.Draft = new ComposerPlan();
        }
        var draft = s.Draft ??= new ComposerPlan();
        var called = false;
        while (s.Part < s.Parts.Count)
        {
            // one call per run: the next part on the next run (parts made without a model follow at once)
            if (called) return Continue(ComposerStages.Structure);
            var text = s.Parts[s.Part];
            var part = s.Parts.Count > 1 ? new ComposerAgents.PartOf(s.Part, s.Parts.Count, draft.Steps) : null;
            var last = s.Part == s.Parts.Count - 1;
            PlanParser.StructureResult? result = null;
            if (await AiUsable(run, ct) && ComposerAgents.Structure(text, s.Instructions, part, s.StructureHints, budget) is { } messages)
            {
                called = true;
                var answer = await Ask(run, ComposerStages.Structure, false, messages, ct);
                if (answer.Wait is { } w) return Waiting(w);
                if (answer.Json is not null) result = PlanParser.Structure(answer.Json);
                // a whole description that gave no step is no answer; a part may only describe the case's information
                if (result is { Steps.Count: 0 } && part is null) result = null;
                if (result is not null) run.AiUsed = true;
                else s.Note(Why(answer, ComposerStages.Structure));
            }
            else if (!s.NoAi) s.Note(HeuristicPlanner.Note);
            // this part from its sentences when the model gave nothing usable for it
            result ??= FromSentences(text, last ? s.Instructions : [], await catalog.Load(run.Who, run.Row.WorkspaceId, ct), run.Row.Name);
            PlanParser.AppendSteps(draft, result);
            foreach (var note in result.Notes) s.Note(note);
            s.Part++;
        }
        if (draft.Steps.Count == 0) return await HeuristicStructure(run, BadOutput(ComposerStages.Structure), ct);
        UseStructure(run, draft.Steps, new PlanParser.StructureResult { Name = draft.Name, Summary = draft.Summary, CaseDue = draft.CaseDue });
        return Continue(ComposerStages.Forms);
    }

    /// <summary>A part of the description read as the no-AI path reads a description.</summary>
    private static PlanParser.StructureResult FromSentences(string text, IReadOnlyList<string> instructions, CatalogSnapshot snapshot, string? name)
    {
        var plan = HeuristicPlanner.Plan(text, instructions, snapshot, name);
        var result = new PlanParser.StructureResult { Name = plan.Name };
        result.Steps.AddRange(plan.Steps);
        return result;
    }

    /// <summary>The new steps as the plan (its forms are made again by the forms stage).</summary>
    private static void UseStructure(Turn run, List<PlanStep> steps, PlanParser.StructureResult from)
    {
        var s = run.State;
        PlanParser.Currency(steps, run.Row.Description);
        var plan = new ComposerPlan
        {
            Name = !string.IsNullOrWhiteSpace(from.Name) ? from.Name : s.Plan?.Name is { Length: > 0 } before ? before : "فرایند پیشنهادی",
            Summary = from.Summary ?? s.Plan?.Summary,
            Category = s.Plan?.Category,
            CaseDue = from.CaseDue ?? s.Plan?.CaseDue,
            Steps = steps,
        };
        foreach (var note in from.Notes) s.Note(note);
        s.Plan = plan;
        s.StructureJson = PlanParser.StructureJson(plan);
        s.Parts = [];
        s.Part = 0;
        s.Draft = null;
    }

    private async Task<Outcome> HeuristicStructure(Turn run, string note, CancellationToken ct)
    {
        var s = run.State;
        var snapshot = await catalog.Load(run.Who, run.Row.WorkspaceId, ct);
        var plan = HeuristicPlanner.Plan(run.Row.Description, s.Instructions, snapshot, run.Row.Name);
        s.Plan = plan;
        s.StructureJson = PlanParser.StructureJson(plan);
        s.Parts = [];
        s.Part = 0;
        s.Draft = null;
        s.Note(note);
        return Continue(ComposerStages.Forms);
    }

    // ================================================================== forms (the form agent)

    private async Task<Outcome> Forms(Turn run, CancellationToken ct)
    {
        var s = run.State;
        if (s.Plan is not { } plan) return Continue(ComposerStages.Structure);
        if (!await AiUsable(run, ct)) return HeuristicForms(run, HeuristicPlanner.Note);
        await Refresh(run, ct);
        var budget = await Budget(ct);
        var steps = ComposerAgents.StepList(plan);

        if (s.Parts.Count == 0 && s.Instructions.Count > 0 && s.FormsJson is { } earlier
            && ComposerAgents.FormsRevision(earlier, steps, run.Row.Description, s.Instructions, s.FormHints, budget) is { } revision)
        {
            var revised = await Ask(run, ComposerStages.Forms, false, revision, ct);
            if (revised.Wait is { } w) return Waiting(w);
            if (revised.Json is not null && PlanParser.Forms(revised.Json, plan) is { Count: > 0 } forms)
            {
                UseForms(run, forms);
                return Continue(ComposerStages.Compile);
            }
            return HeuristicForms(run, Why(revised, ComposerStages.Forms));
        }

        if (s.Parts.Count == 0)
        {
            var room = ComposerAgents.FormsPartTokens(steps, s.Instructions, budget);
            if (!ComposerAgents.Roomy(room)) return HeuristicForms(run, StepsTooLong);
            s.Parts = ComposerAgents.Parts(run.Row.Description, room);
            s.Part = 0;
            s.Draft = new ComposerPlan();
            s.FormsByModel = false;
        }
        var draft = s.Draft ??= new ComposerPlan();
        var called = false;
        while (s.Part < s.Parts.Count)
        {
            if (called) return Continue(ComposerStages.Forms);
            var text = s.Parts[s.Part];
            var part = s.Parts.Count > 1 ? new ComposerAgents.PartOf(s.Part, s.Parts.Count, []) : null;
            var last = s.Part == s.Parts.Count - 1;
            List<PlanForm>? forms = null;
            if (await AiUsable(run, ct) && ComposerAgents.Forms(text, part, steps, s.Instructions, s.FormHints, budget) is { } messages)
            {
                called = true;
                var answer = await Ask(run, ComposerStages.Forms, false, messages, ct);
                if (answer.Wait is { } w) return Waiting(w);
                if (answer.Json is not null) forms = PlanParser.Forms(answer.Json, plan);
                if (forms is { Count: 0 } && part is null) forms = null;
                if (forms is not null) run.AiUsed = true;
                else s.Note(Why(answer, ComposerStages.Forms));
            }
            else if (!s.NoAi) s.Note(HeuristicPlanner.Note);
            forms ??= HeuristicPlanner.Forms(plan, text, last ? s.Instructions : []);
            if (forms.Count > 0 && run.AiUsed) s.FormsByModel = true;
            PlanParser.MergeForms(draft.Forms, forms);
            s.Part++;
        }
        // a model's forms are left as they are (the compiler reports what is missing and the repair round asks for it);
        // forms made from sentences alone get what the steps and conditions need at once
        UseForms(run, draft.Forms, fillGaps: !s.FormsByModel);
        return Continue(ComposerStages.Compile);
    }

    private static void UseForms(Turn run, List<PlanForm> forms, bool fillGaps = false)
    {
        var s = run.State;
        var plan = s.Plan!;
        plan.Forms = forms;
        PlanParser.EnsureForms(plan, fillGaps);
        s.FormsJson = PlanParser.FormsJson(plan);
        s.Parts = [];
        s.Part = 0;
        s.Draft = null;
    }

    private static Outcome HeuristicForms(Turn run, string note)
    {
        var s = run.State;
        var plan = s.Plan!;
        plan.Forms = HeuristicPlanner.Forms(plan, run.Row.Description, s.Instructions);
        PlanParser.EnsureForms(plan, fillGaps: true);
        s.FormsJson = PlanParser.FormsJson(plan);
        s.Parts = [];
        s.Part = 0;
        s.Draft = null;
        s.Note(note);
        return Continue(ComposerStages.Compile);
    }

    // ================================================================== compile

    private async Task<Outcome> Compile(Turn run, CancellationToken ct)
    {
        var s = run.State;
        if (s.Plan is null) return Continue(ComposerStages.Structure);
        var composition = await CompileNow(run, ct);
        return await Decide(run, composition, ct);
    }

    private async Task<Composition> CompileNow(Turn run, CancellationToken ct)
    {
        var snapshot = await catalog.Load(run.Who, run.Row.WorkspaceId, ct);
        var composition = await compiler.Compile(run.Who, run.State.Plan!, snapshot, run.Row.ReadAnswers(),
            new CompileOptions { ProcessName = string.IsNullOrWhiteSpace(run.Row.Name) ? null : run.Row.Name.Trim() }, ct);
        composition.Issues.AddRange(run.State.ReviewNotes);
        return composition;
    }

    /// <summary>
    /// After a compile: a repair round for errors an agent can settle (at most <see cref="ComposerStages.MaxRepairRounds"/>);
    /// when no model can, once, the fields the steps and conditions need given by code; then the review, once; then done.
    /// Answers alone only compile.
    /// </summary>
    private async Task<Outcome> Decide(Turn run, Composition composition, CancellationToken ct)
    {
        var s = run.State;
        if (s.AnswersOnly) return Finish(composition);
        var errors = composition.Issues
            .Where(i => i.Severity == ComposerIssue.Error && i.Code is { } c && ComposerIssue.RepairableCodes.Contains(c)).ToList();
        if (errors.Count > 0)
        {
            var tasks = RepairTasks(errors);
            if (tasks.Count > 0 && s.RepairRounds < ComposerStages.MaxRepairRounds && await AiUsable(run, ct))
            {
                s.RepairRounds++;
                s.Repairs = tasks;
                return Continue(ComposerStages.Repair, composition);
            }
            if (!s.GapsFilled && s.Plan is { } plan)
            {
                s.GapsFilled = true;
                var before = FieldCount(plan);
                PlanParser.EnsureForms(plan, fillGaps: true);
                if (FieldCount(plan) != before)
                {
                    s.FormsJson = PlanParser.FormsJson(plan);
                    s.Note(GapsNote);
                    return Continue(ComposerStages.Compile, composition);
                }
            }
        }
        if (!s.Reviewed && await AiUsable(run, ct)) return Continue(ComposerStages.Review, composition);
        return Finish(composition);
    }

    private static int FieldCount(ComposerPlan plan) => plan.Forms.Sum(f => f.Sections.Sum(x => x.Fields.Count));

    /// <summary>Finished: questions when a required one waits for the person, otherwise ready.</summary>
    private static Outcome Finish(Composition composition) =>
        new(composition.HasOpenQuestions ? CompositionStatus.Questions : CompositionStatus.Ready, ComposerStages.Done, composition);

    /// <summary>The calls of a repair round: the process agent for structure codes, the form agent for field codes.</summary>
    public static List<RepairTask> RepairTasks(IEnumerable<ComposerIssue> errors)
    {
        var tasks = new List<RepairTask>();
        foreach (var (agent, codes) in new[] { (ComposerStages.Structure, ComposerIssue.StructureCodes), (ComposerStages.Forms, ComposerIssue.FormCodes) })
        {
            var issues = errors.Where(e => e.Code is { } c && codes.Contains(c)).Select(e => e.Message.Trim()).Where(m => m.Length > 0).Distinct().Take(12).ToList();
            if (issues.Count > 0) tasks.Add(new RepairTask { Agent = agent, Issues = issues });
        }
        return tasks;
    }

    // ================================================================== repair

    private async Task<Outcome> Repair(Turn run, CancellationToken ct)
    {
        var s = run.State;
        if (s.Plan is not { } plan || s.Repairs.Count == 0)
        {
            s.Repairs.Clear();
            return Continue(ComposerStages.Compile);
        }
        var task = s.Repairs[0];
        if (await AiUsable(run, ct))
        {
            await Refresh(run, ct);
            var forms = task.Agent == ComposerStages.Forms;
            var messages = ComposerAgents.Repair(task.Agent, forms ? PlanParser.FormsJson(plan) : PlanParser.StructureJson(plan), task.Issues,
                forms ? ComposerAgents.StepList(plan) : null, run.Row.Description, forms ? s.FormHints : s.StructureHints, await Budget(ct));
            if (messages is null)
            {
                s.Note(RepairTooLarge);
                Unsettled(s, task);
            }
            else
            {
                var answer = await Ask(run, task.Agent, true, messages, ct);
                if (answer.Wait is { } w) return Waiting(w);
                if (answer.Miss is Miss.None or Miss.BadOutput) s.RepairCalls++;
                if (answer.Json is not null && Apply(s, task, answer.Json, run.Row.Description)) run.AiUsed = true;
                else
                {
                    if (answer.Miss != Miss.Unavailable) s.Note(RepairFailed);
                    Unsettled(s, task);
                }
            }
        }
        else Unsettled(s, task);
        s.Repairs.RemoveAt(0);
        if (s.NoAi)
        {
            // no model for the rest: the round's other calls do not happen
            foreach (var left in s.Repairs) Unsettled(s, left);
            s.Repairs.Clear();
        }
        return Continue(s.Repairs.Count > 0 ? ComposerStages.Repair : ComposerStages.Compile);
    }

    /// <summary>An agent's repaired JSON into the plan; false when it gave nothing usable (the plan stays as it was).</summary>
    private static bool Apply(ComposerState s, RepairTask task, JsonNode json, string description)
    {
        var plan = s.Plan!;
        if (task.Agent == ComposerStages.Forms)
        {
            var forms = PlanParser.Forms(json, plan);
            if (forms.Count == 0) return false;
            plan.Forms = forms;
            PlanParser.EnsureForms(plan, fillGaps: false);
            s.FormsJson = PlanParser.FormsJson(plan);
            return true;
        }
        var parsed = PlanParser.Structure(json);
        if (parsed.Steps.Count == 0) return false;
        PlanParser.Currency(parsed.Steps, description);
        plan.Steps = parsed.Steps;
        if (parsed.Name is { } name) plan.Name = name;
        plan.Summary = parsed.Summary ?? plan.Summary;
        plan.CaseDue = parsed.CaseDue ?? plan.CaseDue;
        foreach (var note in parsed.Notes) s.Note(note);
        // the forms keep their fields; step forms and the fields' steps follow the steps that are left
        PlanParser.EnsureForms(plan, fillGaps: false);
        s.StructureJson = PlanParser.StructureJson(plan);
        s.FormsJson = PlanParser.FormsJson(plan);
        return true;
    }

    /// <summary>A round's call that did not happen or gave nothing: the critic's issue it carried stays as a warning (a
    /// compile's error shows again at the next compile anyway).</summary>
    private static void Unsettled(ComposerState s, RepairTask task)
    {
        if (!task.Review) return;
        foreach (var issue in task.Issues)
            s.ReviewNotes.Add(new ComposerIssue(ComposerIssue.Warning, "بازبینی: " + issue, null, ReviewCode));
    }

    // ================================================================== review (the critic)

    private async Task<Outcome> Review(Turn run, CancellationToken ct)
    {
        var s = run.State;
        var composition = run.Row.ReadPreview();
        if (composition is null || s.Plan is null) return Continue(ComposerStages.Compile);
        if (!await AiUsable(run, ct)) return Finish(composition);
        var messages = ComposerAgents.Review(run.Row.Description, ComposerAgents.Summary(composition, s.Plan), await Budget(ct));
        if (messages is null)
        {
            s.Note(ReviewTooLong);
            return Finish(composition);
        }
        var answer = await Ask(run, ComposerStages.Review, false, messages, ct);
        if (answer.Wait is { } w) return Waiting(w);
        if (answer.Json is null)
        {
            if (answer.Miss != Miss.Unavailable) s.Note(ReviewFailed);
            return Finish(composition);
        }
        run.AiUsed = true;
        s.Reviewed = true;
        var issues = PlanParser.Review(answer.Json);
        s.ReviewNotes = issues.Where(i => i.Severity != "high")
            .Select(i => new ComposerIssue(ComposerIssue.Info, "بازبینی: " + i.Message + (i.Fix is { } fix ? " — " + fix : ""), null, ReviewCode)).ToList();
        var high = issues.Where(i => i.Severity == "high").ToList();
        if (high.Count > 0)
        {
            // one more round to the agent the issue is about, with the issue as its instruction
            s.Repairs = high.GroupBy(i => i.About is "form" or "field" ? ComposerStages.Forms : ComposerStages.Structure)
                .Select(g => new RepairTask { Agent = g.Key, Issues = g.Select(i => i.Message + (i.Fix is { } fix ? " — " + fix : "")).ToList(), Review = true })
                .ToList();
            return Continue(ComposerStages.Repair, composition);
        }
        composition.Issues.AddRange(s.ReviewNotes);
        return Finish(composition);
    }

    // ================================================================== the model

    private enum Miss { None, Busy, Unavailable, BadOutput, GaveUp }

    private sealed record Answer(JsonNode? Json, Miss Miss, TimeSpan? Wait = null);

    /// <summary>
    /// An agent's JSON, or why there is none (§2): busy → wait and retry (after the last attempt, or a second model timeout,
    /// the stage goes on without it); unavailable → no model for the rest of this run of the pipeline; an unusable answer
    /// → this stage without it.
    /// </summary>
    private async Task<Answer> Ask(Turn run, string agent, bool repair, List<ChatMessage> messages, CancellationToken ct)
    {
        try
        {
            return new Answer(await agents.Ask(agent, repair, run.Row.OwnerId, messages, ct), Miss.None);
        }
        catch (AiBusyException e)
        {
            var job = run.Job;
            if (job.Attempt >= job.MaxAttempts || e.ModelTimedOut && job.Attempt >= 2) return new Answer(null, Miss.GaveUp);
            return new Answer(null, Miss.Busy, TimeSpan.FromSeconds(Math.Clamp(e.RetryAfterSeconds, 5, 120)));
        }
        catch (AiUnavailableException e)
        {
            log.LogInformation("composer: no model for {Agent}: {Message}", agent, e.Message);
            run.State.NoAi = true;
            return new Answer(null, Miss.Unavailable);
        }
        catch (ApiException e) when (e.Code == "ai_bad_output")
        {
            return new Answer(null, Miss.BadOutput);
        }
    }

    /// <summary>The note of a stage built from the sentences because the model gave nothing.</summary>
    private static string Why(Answer answer, string stage) => answer.Miss switch
    {
        Miss.Unavailable => HeuristicPlanner.Note,
        Miss.GaveUp => GaveUp(stage),
        _ => BadOutput(stage),
    };

    /// <summary>A model may be asked: not after it was unavailable in this run of the pipeline, not for answers alone, not
    /// with the setting off or no chat model.</summary>
    private async Task<bool> AiUsable(Turn run, CancellationToken ct)
    {
        var s = run.State;
        if (s.NoAi || s.AnswersOnly) return false;
        if ((await settings.Get<ProcessSettings>(ct)).AiComposer && ai.IsAvailable(AiCapability.Chat)) return true;
        s.NoAi = true;
        return false;
    }

    private async Task<int> Budget(CancellationToken ct) => ComposerAgents.Budget(await settings.Get<AiSettings>(ct));

    // ================================================================== the person

    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    /// <summary>The owner as a person of their own (as bulk operations run), or null when the account is gone or not active.
    /// The session id marks the composition in the audit trail; the address and agent are those of the request that
    /// started (or restarted) it, which conditions of role assignments read.</summary>
    private async Task<UserContext?> Person(CompositionRow row, CancellationToken ct)
    {
        var u = await db.One<PersonRow>("""
            select id, username::text as username, display_name, org_unit_id, is_system_admin, status, deleted_at from iam.users where id = @id
            """, new { id = row.OwnerId }, ct);
        if (u is null || u.DeletedAt is not null || u.Status != "active") return null;
        var who = UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "composer:" + row.Id), row.Ip);
        who.UserAgent = row.UserAgent;
        return who;
    }

    private sealed class WorkspaceRow
    {
        public Guid SecurableId { get; set; }
        public string Name { get; set; } = "";
        public bool Archived { get; set; }
    }

    /// <summary>Why the owner may not go on in the workspace now (rights asked at every run, as at the start), or null.</summary>
    private async Task<string?> Refusal(UserContext who, Guid workspaceId, CancellationToken ct)
    {
        var ws = await db.One<WorkspaceRow>("select securable_id, name, archived_at is not null as archived from core.workspaces where id = @workspaceId",
            new { workspaceId }, ct);
        if (ws is null) return WorkspaceGone;
        var perms = await access.Effective(who, ws.SecurableId, ct);
        if (!perms.Has(Perm.DesignProcess) || !perms.Has(Perm.ManageLists)) return NoRights;
        return ws.Archived ? WorkspaceGuard.Refusal(ws.Name).Message : null;
    }

    /// <summary>The composition ends failed at this stage (a retry resumes there) when it is still this job's.</summary>
    private async Task<JobOutcome> End(CompositionRow row, Guid jobId, string stage, ComposerState state, string error, CancellationToken ct)
    {
        state.FailedStage = stage;
        state.StatusLine = null;
        if (await store.Fail(row.Id, jobId, stage, state, error, ct) > 0) await Tell(row, CompositionStatus.Failed, stage);
        return Result(row.Id, stage);
    }

    /// <summary>The owner's page hears every change (composer.updated); best effort, the page also polls.</summary>
    private async Task Tell(CompositionRow row, string status, string? stage)
    {
        try { await live.ToUser(row.OwnerId, ComposerService.LiveEvent, new { id = row.Id, status, stage }); }
        catch (Exception e) { log.LogDebug(e, "composer.updated not sent"); }
    }
}
