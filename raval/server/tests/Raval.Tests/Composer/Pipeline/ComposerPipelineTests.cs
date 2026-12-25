using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Store;
using Raval.Modules.Workspaces;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// The composer's stage machine driven one run at a time (docs/spec/COMPOSER.md §2): the agents in order, the questions
/// and answers, instructions, the bounded repair rounds, the critic's extra round, and every way the model can fail —
/// unavailable, busy, an unusable answer — each falling back without losing the composition.
/// </summary>
public class ComposerPipelineTests(ComposerTestApp app) : IClassFixture<ComposerTestApp>
{
    private const string Structure = "process.compose.structure";
    private const string Forms = "process.compose.forms";
    private const string Repair = "process.compose.repair";
    private const string Review = "process.compose.review";

    // ------------------------------------------------------------------------------------------ the way through

    [DbFact]
    public async Task A_description_becomes_a_ready_composition_one_stage_per_run()
    {
        app.Reset();
        app.Rules = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        Assert.Equal(("queued", "gather"), await app.Row(id));
        Assert.Equal("queued", await app.JobStatus(id));
        // the job is the person's (fair turns between owners) and carries no description: which composition, which stage
        var job = await app.Db.One<(string Lane, Guid? OwnerId, string Payload)>("""
            select j.lane, j.owner_id, j.payload::text from core.jobs j join bpm.compositions c on c.job_id = j.id where c.id = @id
            """, new { id });
        Assert.Equal(("ai", (Guid?)d.User), (job.Lane, job.OwnerId));
        Assert.Equal(["compositionId", "stage"], JsonNode.Parse(job.Payload)!.AsObject().Select(p => p.Key).Order());

        // gather, structure, forms, compile, review
        Assert.Equal(5, await app.Drive(id));
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal("done", await app.JobStatus(id));
        Assert.Equal([Structure, Forms, Review], app.Ai.Features);
        Assert.All(app.Ai.Calls, c => Assert.Equal(d.User, c.Caller.UserId));
        Assert.Contains("مدیر مستقیم", Answers.UserText(app.Ai.Calls[0].Request));
        // the hints of the agents came from the directory, once
        Assert.Equal(1, app.Directory.HintCalls);
        Assert.Contains("کارشناس منابع انسانی", Answers.UserText(app.Ai.Calls[0].Request));
        Assert.Single(app.Compiler.Calls);

        var view = await d.Client.Read(id);
        Assert.Equal("ready", view.S("status"));
        Assert.Equal("done", view.S("stage"));
        Assert.Equal("درخواست مرخصی", view.S("name"));
        Assert.False(view["named"]!.GetValue<bool>());
        Assert.True(view["aiUsed"]!.GetValue<bool>());
        Assert.Null(view.S("statusLine"));
        Assert.Equal("فرم درخواست مرخصی", view["preview"]!["forms"]![0].S("title"));
        Assert.Equal(2, view["preview"]!["steps"]!.AsArray().Count);
        var stages = view.Stages();
        foreach (var done in new[] { "gather", "structure", "forms", "compile", "review" }) Assert.Equal("done", stages[done]);
        Assert.Equal("skipped", stages["repair"]);

        // the owner's page heard every change, from queued to ready
        var heard = app.Live.Data(d.User, ComposerService.LiveEvent).Where(e => e.S("id") == id.ToString()).ToList();
        Assert.Equal(("queued", "gather"), (heard[0].S("status"), heard[0].S("stage")));
        Assert.Equal(("ready", "done"), (heard[^1].S("status"), heard[^1].S("stage")));
        Assert.Contains(heard, e => e.S("status") == "running");

        var started = Assert.Single(await app.Audit(id), a => a.Action == "composer.started");
        Assert.Equal(Answers.Description.Length, started.Details!["length"]!.GetValue<int>());
        Assert.Equal(d.Workspace.ToString(), started.Details.S("workspaceId"));
    }

    [DbFact]
    public async Task A_required_question_waits_for_its_answer_which_compiles_again_without_a_model()
    {
        app.Reset();
        app.Compiler.Questions = (_, answers) =>
        [
            new ComposerQuestion
            {
                Id = "actor:s2", Kind = "actor", Text = "کدام کارشناس منابع انسانی درخواست را ثبت می‌کند؟", AllowText = true, About = "s2",
                Answer = answers.FirstOrDefault(a => a.QuestionId == "actor:s2")?.Value,
            },
        ];
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        Assert.Equal(("questions", "done"), await app.Row(id));
        Assert.Equal("composer_not_ready", (await d.Client.Commit(id)).Body.Code());

        var calls = app.Ai.Calls.Count;
        var answered = await d.Client.Answer(id, new { answers = new[] { new { questionId = "actor:s2", value = "کارشناس کارگزینی" } } });
        Assert.Equal(200, answered.Status);
        Assert.Equal(("queued", "compile"), await app.Row(id));
        Assert.Equal(1, await app.Drive(id));
        Assert.Equal(("ready", "done"), await app.Row(id));
        // answers alone compile again: no agent, no review
        Assert.Equal(calls, app.Ai.Calls.Count);
        Assert.Equal(1, app.Compiler.Calls[^1].Answers);
        var view = await d.Client.Read(id);
        Assert.Equal("کارشناس کارگزینی", view["preview"]!["questions"]![0].S("answer"));
        Assert.Contains(await app.Audit(id), a => a.Action == "composer.answered" && a.Details.S("stage") == "compile");

        // an empty answer takes the earlier one back: the question is open again
        Assert.Equal(200, (await d.Client.Answer(id, new { answers = new[] { new { questionId = "actor:s2", value = "" } } })).Status);
        await app.Drive(id);
        Assert.Equal(("questions", "done"), await app.Row(id));
        Assert.Equal(0, app.Compiler.Calls[^1].Answers);
        Assert.Equal(calls, app.Ai.Calls.Count);
    }

    [DbFact]
    public async Task An_instruction_makes_the_plan_again_from_the_agents_earlier_answers()
    {
        app.Reset();
        app.Rules = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        var before = app.Ai.Calls.Count;

        const string instruction = "پس از تأیید مدیر، کارشناس حقوقی هم درخواست را بررسی کند.";
        Assert.Equal(200, (await d.Client.Answer(id, new { instruction })).Status);
        Assert.Equal(("queued", "structure"), await app.Row(id));
        // structure, forms, compile, review
        Assert.Equal(4, await app.Drive(id));
        Assert.Equal(("ready", "done"), await app.Row(id));
        var revision = app.Ai.Calls.Skip(before).ToList();
        Assert.Equal([Structure, Forms, Review], revision.Select(c => c.Caller.Feature));
        foreach (var call in revision.Take(2))
        {
            var text = Answers.UserText(call.Request);
            Assert.Contains("پاسخ پیشین تو", text);
            Assert.Contains(instruction, text);
        }
        var view = await d.Client.Read(id);
        Assert.Equal([instruction], view["instructions"]!.AsArray().Select(i => i!.GetValue<string>()));
        Assert.Contains(await app.Audit(id), a => a.Action == "composer.revised" && a.Details.S("stage") == "structure");
    }

    // ------------------------------------------------------------------------------------------ repair and review

    [DbFact]
    public async Task Repair_rounds_are_bounded_and_what_is_left_stays_in_the_preview()
    {
        app.Reset();
        app.Rules = false;
        const string message = "شرط مرحلهٔ «تأیید مدیر مستقیم» فیلد «مبلغ» را می‌خواند که در هیچ فرمی نیست.";
        app.Compiler.Issues = _ => [new ComposerIssue(ComposerIssue.Error, message, "s1", "unknown_field")];
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal([Structure, Forms, Repair, Repair, Review], app.Ai.Features);
        // a field's absence in a condition is the process agent's to repair, with the issue in its prompt
        foreach (var call in app.Ai.Calls.Where(c => c.Caller.Feature == Repair))
        {
            Assert.True(Answers.IsStructure(call.Request));
            Assert.Contains(message, Answers.UserText(call.Request));
        }
        var view = await d.Client.Read(id);
        Assert.Equal("done", view.Stages()["repair"]);
        Assert.Contains(view["preview"]!["issues"]!.AsArray(), i => i.S("message") == message && i.S("severity") == "error");

        // an error in the preview blocks the commit
        var commit = await d.Client.Commit(id);
        Assert.Equal((409, "composition_errors"), (commit.Status, commit.Body.Code()));
        Assert.Contains(commit.Body!["extra"]!["issues"]!.AsArray(), i => i.S("message") == message);
        Assert.Equal(("ready", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task A_high_issue_of_the_critic_gets_one_more_round_from_the_agent_it_is_about()
    {
        app.Reset();
        app.Rules = false;
        var reviews = 0;
        app.Ai.Responder = (r, caller) => caller.Feature == Review
            ? ++reviews == 1
                ? """
                  {"issues":[
                    {"severity":"high","about":"field","message":"فرم، علت مرخصی را نمی‌پرسد.","fix":"فیلد علت مرخصی را به فرم درخواست اضافه کن."},
                    {"severity":"low","about":"step","message":"مهلت ثبت در کارگزینی گفته نشده است."}
                  ]}
                  """
                : Answers.NoIssues
            : Answers.Default(r, caller);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        // the critic once; its high issue to the form agent as a repair; no second review
        Assert.Equal([Structure, Forms, Review, Repair], app.Ai.Features);
        var repair = app.Ai.Calls[^1];
        Assert.True(Answers.IsForms(repair.Request));
        Assert.Contains("فرم، علت مرخصی را نمی‌پرسد.", Answers.UserText(repair.Request));
        Assert.Contains("فیلد علت مرخصی را به فرم درخواست اضافه کن.", Answers.UserText(repair.Request));
        Assert.Equal(2, app.Compiler.Calls.Count);
        // the low issue stays a note of the preview
        var view = await d.Client.Read(id);
        Assert.Contains(view["preview"]!["issues"]!.AsArray(),
            i => i.S("message") == "بازبینی: مهلت ثبت در کارگزینی گفته نشده است." && i.S("code") == ComposerPipeline.ReviewCode);
        Assert.Equal("done", view.Stages()["review"]);
    }

    // ------------------------------------------------------------------------------------------ the model failing

    [DbFact]
    public async Task Without_a_model_the_composition_is_built_from_the_sentences()
    {
        app.Reset();
        app.Rules = false;
        app.Ai.Available = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Empty(app.Ai.Calls);
        // hints are for the agents only
        Assert.Equal(0, app.Directory.HintCalls);
        var view = await d.Client.Read(id);
        Assert.False(view["aiUsed"]!.GetValue<bool>());
        Assert.Contains(HeuristicPlanner.Note, view.Notes());
        Assert.NotEmpty(view["preview"]!["steps"]!.AsArray());
        Assert.NotEmpty(view["preview"]!["forms"]!.AsArray());
        var stages = view.Stages();
        Assert.Equal("skipped", stages["repair"]);
        Assert.Equal("skipped", stages["review"]);
    }

    [DbFact]
    public async Task A_model_that_goes_away_midway_leaves_the_remaining_stages_to_the_sentences()
    {
        app.Reset();
        app.Rules = false;
        app.Ai.Responder = (r, caller) => Answers.IsForms(r) ? throw new AiUnavailableException() : Answers.Default(r, caller);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        // the forms call failed; nothing is asked after it (no review)
        Assert.Equal([Structure, Forms], app.Ai.Features);
        var view = await d.Client.Read(id);
        Assert.True(view["aiUsed"]!.GetValue<bool>());
        Assert.Contains(HeuristicPlanner.Note, view.Notes());
        Assert.NotEmpty(view["preview"]!["forms"]!.AsArray());
        Assert.Equal("skipped", view.Stages()["review"]);
    }

    [DbFact]
    public async Task A_busy_queue_waits_with_a_status_line_and_goes_on()
    {
        app.Reset();
        app.Rules = false;
        var busy = 1;
        app.Ai.Responder = (r, caller) => Answers.IsStructure(r) && busy-- > 0 ? throw new AiBusyException(30) : Answers.Default(r, caller);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);

        Assert.Equal(JobOutcomeKind.Continue, (await app.Step(id))!.Kind);
        var waited = await app.Step(id);
        Assert.Equal(JobOutcomeKind.Retry, waited!.Kind);
        Assert.Equal(("running", "structure"), await app.Row(id));
        var job = await app.Db.One<(string Status, string? LastError, bool Later)>("""
            select j.status, j.last_error, j.run_at > now() + interval '20 seconds' from core.jobs j join bpm.compositions c on c.job_id = j.id where c.id = @id
            """, new { id });
        Assert.Equal(("queued", ComposerPipeline.BusyLine, true), job);
        Assert.Equal(ComposerPipeline.BusyLine, (await d.Client.Read(id)).S("statusLine"));
        Assert.Equal("صف هوش مصنوعی پر است؛ کمی بعد ادامه می‌دهد", ComposerPipeline.BusyLine);

        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal([Structure, Structure, Forms, Review], app.Ai.Features);
        Assert.Null((await d.Client.Read(id)).S("statusLine"));
    }

    [DbFact]
    public async Task A_queue_busy_until_the_last_attempt_builds_that_stage_from_the_sentences()
    {
        app.Reset();
        app.Rules = false;
        app.Ai.Responder = (r, caller) => Answers.IsStructure(r) ? throw new AiBusyException(10) : Answers.Default(r, caller);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Db.Exec("update core.jobs set max_attempts = 2 where id = (select job_id from bpm.compositions where id = @id)", new { id });
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal([Structure, Structure, Forms, Review], app.Ai.Features);
        var view = await d.Client.Read(id);
        Assert.Contains("هوش مصنوعی در این مدت برای «طراحی مراحل و مسئولان» پاسخ نداد؛ این بخش از جمله‌های شرح ساخته شد.", view.Notes());
        Assert.NotEmpty(view["preview"]!["steps"]!.AsArray());
        Assert.Null(view.S("statusLine"));
    }

    [DbFact]
    public async Task An_unusable_answer_falls_back_for_that_stage_only()
    {
        app.Reset();
        app.Rules = false;
        app.Ai.Responder = (r, caller) => Answers.IsStructure(r) ? "این پاسخ قالب درستی ندارد" : Answers.Default(r, caller);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);

        Assert.Equal(("ready", "done"), await app.Row(id));
        // the gateway's one repair attempt of the JSON, then the stage from the sentences; the next agents are still asked
        Assert.Equal([Structure, Structure, Forms, Review], app.Ai.Features);
        var notes = (await d.Client.Read(id)).Notes();
        Assert.Contains("پاسخ هوش مصنوعی برای «طراحی مراحل و مسئولان» قابل استفاده نبود؛ این بخش از جمله‌های شرح ساخته شد.", notes);
        Assert.DoesNotContain(notes, n => n.Contains("طراحی فرم‌ها و فیلدها", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------ stopping and going on

    [DbFact]
    public async Task Cancel_stops_the_composition_and_its_job()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Step(id);
        Assert.Equal(("running", "structure"), await app.Row(id));

        Assert.Equal(200, (await d.Client.Cancel(id)).Status);
        Assert.Equal(("cancelled", "structure"), await app.Row(id));
        Assert.Equal("cancelled", await app.JobStatus(id));
        Assert.Null(await app.Step(id));
        Assert.Contains(await app.Audit(id), a => a.Action == "composer.cancelled" && a.Details.S("stage") == "structure");
        var heard = app.Live.Data(d.User, ComposerService.LiveEvent).Where(e => e.S("id") == id.ToString()).ToList();
        Assert.Equal("cancelled", heard[^1].S("status"));

        // nothing goes on from a cancelled composition
        Assert.Equal("composer_state", (await d.Client.Cancel(id)).Body.Code());
        Assert.Equal("composer_state", (await d.Client.Retry(id)).Body.Code());
        Assert.Equal("composer_state", (await d.Client.Answer(id, new { instruction = "مرحلهٔ دیگری اضافه کن." })).Body.Code());
        Assert.Equal("composer_not_ready", (await d.Client.Commit(id)).Body.Code());
        Assert.Equal("cancelled", (await d.Client.Read(id)).S("status"));
    }

    [DbFact]
    public async Task A_composition_that_failed_resumes_where_it_stopped()
    {
        app.Reset();
        app.Rules = false;
        app.Compiler.Throw = ApiException.BadRequest("طرح این فرایند ساخته نمی‌شود.", "plan_invalid");
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        // gather, structure, forms, compile (refused)
        Assert.Equal(4, await app.Drive(id));
        Assert.Equal(("failed", "compile"), await app.Row(id));
        Assert.Equal("طرح این فرایند ساخته نمی‌شود.", (await d.Client.Read(id)).S("error"));
        Assert.Equal("composer_state", (await d.Client.Cancel(id)).Body.Code());

        app.Compiler.Throw = null;
        var before = app.Ai.Calls.Count;
        Assert.Equal(200, (await d.Client.Retry(id)).Status);
        Assert.Equal(("queued", "compile"), await app.Row(id));
        Assert.Contains(await app.Audit(id), a => a.Action == "composer.retried" && a.Details.S("stage") == "compile");
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        // the plan was kept: only the review is asked, which had not happened
        Assert.Equal([Review], app.Ai.Calls.Skip(before).Select(c => c.Caller.Feature));
        Assert.Null((await d.Client.Read(id)).S("error"));
    }

    [DbFact]
    public async Task An_error_is_retried_by_the_queue_and_the_last_attempt_ends_the_composition()
    {
        app.Reset();
        app.Compiler.Throw = new InvalidOperationException("the compiler broke");
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        for (var i = 0; i < 3; i++) Assert.Equal(JobOutcomeKind.Continue, (await app.Step(id))!.Kind);

        // an attempt that is not the last: the queue retries it, the composition goes on running
        Assert.Equal(JobOutcomeKind.Retry, (await app.Step(id))!.Kind);
        Assert.Equal(("running", "compile"), await app.Row(id));
        Assert.Equal("queued", await app.JobStatus(id));

        await app.Db.Exec("update core.jobs set max_attempts = 2 where id = (select job_id from bpm.compositions where id = @id)", new { id });
        Assert.Equal(JobOutcomeKind.Retry, (await app.Step(id))!.Kind);
        Assert.Equal("dead", await app.JobStatus(id));
        Assert.Equal(("failed", "compile"), await app.Row(id));
        Assert.Equal(ComposerPipeline.Unfinished("compile"), (await d.Client.Read(id)).S("error"));

        app.Compiler.Throw = null;
        Assert.Equal(200, (await d.Client.Retry(id)).Status);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
    }

    [DbFact]
    public async Task A_composition_whose_job_ended_without_it_is_failed_when_read()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Step(id);
        // an operator took the job off the queue
        await app.Db.Exec("update core.jobs set status = 'dead', finished_at = now() where id = (select job_id from bpm.compositions where id = @id)", new { id });

        var view = await d.Client.Read(id);
        Assert.Equal(("failed", "structure"), (view.S("status"), view.S("stage")));
        Assert.Equal(ComposerService.Stopped, view.S("error"));
        Assert.Equal("failed", app.Live.Data(d.User, ComposerService.LiveEvent).Last(e => e.S("id") == id.ToString()).S("status"));
        Assert.Equal(200, (await d.Client.Retry(id)).Status);
        Assert.Equal(("queued", "structure"), await app.Row(id));
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
    }

    // ------------------------------------------------------------------------------------------ rights asked at every run

    [DbFact]
    public async Task A_workspace_archived_during_the_run_ends_it()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Step(id);
        await app.Archive(d.Workspace);

        await app.Step(id);
        Assert.Equal(("failed", "structure"), await app.Row(id));
        var view = await d.Client.Read(id);
        Assert.Equal(WorkspaceGuard.Code, (await d.Client.Retry(id)).Body.Code());
        Assert.Contains("بایگانی", view.S("error"));
        Assert.Empty(app.Ai.Calls);
    }

    [DbFact]
    public async Task Rights_lost_during_the_run_end_it()
    {
        app.Reset();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Step(id);
        await app.Revoke(d.Workspace, d.User);

        await app.Step(id);
        Assert.Equal(("failed", "structure"), await app.Row(id));
        Assert.Equal(ComposerPipeline.NoRights, (await d.Client.Read(id)).S("error"));
        Assert.Equal(403, (await d.Client.Retry(id)).Status);
        Assert.Empty(app.Ai.Calls);
    }

    [DbFact]
    public async Task The_setting_off_refuses_new_compositions_and_builds_those_running_without_a_model()
    {
        app.Reset();
        app.Rules = false;
        var d = await app.Designer();
        var running = await d.Client.Compose(d.Workspace);
        try
        {
            await app.SetComposer(false);
            var refused = await d.Client.Call(HttpMethod.Post, ComposerHttp.Base, new { workspaceId = d.Workspace, description = Answers.Description });
            Assert.Equal((400, "composer_disabled"), (refused.Status, refused.Body.Code()));

            await app.Drive(running);
            Assert.Equal(("ready", "done"), await app.Row(running));
            Assert.Empty(app.Ai.Calls);
            Assert.Contains(HeuristicPlanner.Note, (await d.Client.Read(running)).Notes());
        }
        finally
        {
            await app.SetComposer(true);
        }
    }

    // ------------------------------------------------------------------------------------------ retention

    [DbFact]
    public async Task The_daily_cleanup_deletes_old_compositions_not_being_worked_on()
    {
        app.Reset();
        var d = await app.Designer();
        async Task<Guid> Row(string status, int daysOld)
        {
            var id = Guid.CreateVersion7();
            await app.Db.Exec("""
                insert into bpm.compositions (id, owner_id, workspace_id, status, stage, description, created_at, updated_at)
                values (@id, @owner, @ws, @status, 'done', 'شرح آزمایشی یک فرایند قدیمی برای پاک‌سازی', now() - make_interval(days => @daysOld), now() - make_interval(days => @daysOld))
                """, new { id, owner = d.User, ws = d.Workspace, status, daysOld });
            return id;
        }
        var oldReady = await Row("ready", 40);
        var oldCommitted = await Row("committed", 31);
        var oldFailed = await Row("failed", 60);
        var oldRunning = await Row("running", 40);
        var oldQueued = await Row("queued", 40);
        var recent = await Row("ready", 5);

        var outcome = await app.WithScope(sp => sp.GetRequiredService<ComposerCleanupJob>().Handle(new JobContext
        {
            Id = Guid.CreateVersion7(), Kind = ComposerCleanupJob.KindName, Lane = Lanes.System, Payload = [], Attempt = 1, MaxAttempts = 1,
            Services = sp,
        }, default));
        Assert.Equal(JobOutcomeKind.Done, outcome.Kind);
        Assert.True(outcome.Result!["removed"]!.GetValue<int>() >= 3);
        var left = (await app.Db.Query<Guid>("select id from bpm.compositions where id = any(@ids)",
            new { ids = new[] { oldReady, oldCommitted, oldFailed, oldRunning, oldQueued, recent } })).ToHashSet();
        Assert.Equal(new HashSet<Guid> { oldRunning, oldQueued, recent }, left);

        // a system job, once a day
        Assert.Contains(app.Services.GetServices<RecurringJob>(), r => r.Kind == ComposerCleanupJob.KindName && r.Lane == Lanes.System && r.DailyAt is not null);
        Assert.True(app.Services.GetRequiredService<JobRegistry>().TryGet(ComposeJob.KindName, out var compose));
        Assert.Equal(Lanes.Ai, compose.Lane);
        Assert.True(compose.Shown.SetEquals(["compositionId", "stage"]));
    }
}
