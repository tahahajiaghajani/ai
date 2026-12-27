using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Composer.Pipeline;

/// <summary>
/// The composer reading by rules first (docs/spec/COMPOSER.md §2.1), driven one run at a time: what the rules read whole asks no
/// model, what they are not certain of is read by the model too and the plan that fits the words better is kept, later
/// instructions change a read plan in place, and a model adds nothing the person did not say.
/// </summary>
public class ReadingPipelineTests(ComposerTestApp app) : IClassFixture<ComposerTestApp>
{
    private const string Structure = "process.compose.structure";
    private const string Forms = "process.compose.forms";

    private void Start()
    {
        app.Reset();
        foreach (var role in new[] { "رئیس شعبه", "کارشناس منابع انسانی", "مدیر منابع انسانی", "مدیر مالی", "کارشناس حقوقی" }) app.Directory.Named.Add(("role", role));
        app.Directory.Named.Add(("unit", "اداره مالی"));
    }

    private ComposerPlan Plan => app.Compiler.Calls[^1].Plan;
    private static List<string> Labels(ComposerPlan plan, string step = "start") =>
        [.. plan.Forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields).Where(f => (f.Step ?? "start") == step).Select(f => f.Label)];

    // ------------------------------------------------------------------------------------------ without a model

    [DbFact]
    public async Task What_the_rules_read_whole_asks_no_model()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        // gather, structure, forms, compile
        Assert.Equal(4, await app.Drive(id));
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Empty(app.Ai.Calls);

        Assert.Equal("درخواست مرخصی", Plan.Name);
        Assert.Equal([("s1", "approval", "initiatorManager"), ("s2", "task", "role")], Plan.Steps.Select(s => (s.Id, s.Kind, s.Actor!.Kind)));
        Assert.Equal("کارشناس منابع انسانی", Plan.Steps[1].Actor!.Name);
        Assert.Equal(["تاریخ شروع", "تعداد روز"], Labels(Plan));
        Assert.Equal(["شمارهٔ ثبت"], Labels(Plan, "s2"));
        Assert.Equal(("date", "number"), (PlanParser.FindField(Plan, "تاریخ شروع")!.Type, PlanParser.FindField(Plan, "تعداد روز")!.Type));

        var view = await d.Client.Read(id);
        Assert.False(view["aiUsed"]?.GetValue<bool>() ?? false);
        // no agent made it: nothing to repair, nothing for a critic
        var stages = view.Stages();
        Assert.Equal("skipped", stages["repair"]);
        Assert.Equal("skipped", stages["review"]);
        foreach (var done in new[] { "gather", "structure", "forms", "compile" }) Assert.Equal("done", stages[done]);
        // it says what the text left open: what a refusal leads to
        Assert.DoesNotContain(view.Notes(), n => n.Contains("هوش مصنوعی", StringComparison.Ordinal));
    }

    [DbFact]
    public async Task Without_a_model_the_rules_still_read_what_they_are_not_certain_of()
    {
        Start();
        app.Ai.Available = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, "کارمند درخواست وام را با مبلغ وام و علت وام ثبت می‌کند. مدیر مالی درخواست را تأیید می‌کند. حواسمان به آبروی همکار هم باشد و پرونده در راهرو نچرخد.");
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal(["مبلغ وام", "علت وام"], Labels(Plan));
        Assert.Equal(("approval", "مدیر مالی"), (Plan.Steps[0].Kind, Plan.Steps[0].Actor!.Name));
        // the last sentence changed nothing in the plan: the person is told
        Assert.Contains((await d.Client.Read(id)).Notes(), n => n.Contains("آبروی همکار", StringComparison.Ordinal));
    }

    /// <summary>A reading that runs out of time before it gives a plan — past its limit outside any of its steps, as the words of the text
    /// are made whole («HR») or the plan is made — gives none, and the draft made instead says that a part of the text was not read:
    /// the sentences' without a model, the model's (held to a reading out of time too) with one.</summary>
    [DbTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reading_out_of_time_before_its_plan_is_told_on_the_draft_made_instead(bool model)
    {
        Start();
        app.Ai.Available = model;
        app.ReadingLimit = TimeSpan.FromMilliseconds(-10);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, "کارمند درخواست مرخصی را با تاریخ شروع ثبت می‌کند. کارشناس HR درخواست را بررسی می‌کند. رئیس شعبه تأیید می‌کند.");
        await app.Drive(id);
        var notes = (await d.Client.Read(id)).Notes();
        Assert.Contains(ReadingTime.Note, notes);
        if (model) Assert.NotEmpty(app.Ai.Calls);
        else Assert.Contains(HeuristicPlanner.Note, notes);
    }

    // ------------------------------------------------------------------------------------------ later instructions

    /// <summary>«رئیس شعبه کارشناس را تعیین می‌کند»: the field picks a person, and the step after it is theirs by the field's own name; a limit in brackets is the
    /// field's, in rials.</summary>
    [DbFact]
    public async Task Who_is_chosen_and_what_may_be_entered_are_settings_of_the_fields()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, "فرایند درخواست پاداش: کارمند مبلغ (حداکثر ۵۰ میلیون تومان)، امتیاز (۱ تا ۵) و دلیل را ثبت می‌کند. رئیس شعبه کارشناس مسئول را تعیین می‌کند. کارشناس مسئول نتیجه بررسی را می‌نویسد.");
        await app.Drive(id);
        Assert.Empty(app.Ai.Calls);

        PlanField Of(string label) => PlanParser.FindField(Plan, label)!;
        Assert.Equal(("currency", null, 500_000_000m), (Of("مبلغ").Type, Of("مبلغ").Min, Of("مبلغ").Max));
        Assert.Equal(("number", 1m, 5m), (Of("امتیاز").Type, Of("امتیاز").Min, Of("امتیاز").Max));
        Assert.Equal(("user", "s1"), (Of("کارشناس مسئول").Type, Of("کارشناس مسئول").Step));
        Assert.Equal((ActorKinds.Role, "کارشناس مسئول"), (Plan.Steps[1].Actor!.Kind, Plan.Steps[1].Actor!.Name));
    }

    /// <summary>The preview shows the person's own words beside each step — not the plain words the rules read them in — and a later instruction's beside what it added.</summary>
    [DbFact]
    public async Task Each_step_of_the_preview_is_beside_the_words_it_comes_from()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, "فرایند درخواست پاداش: کارمند مبلغ و دلیل را ثبت می‌کند. تا ۱۰ میلیون تومان را رئیس شعبه تأیید می‌کند و بیشتر از آن را مدیر مالی. اداره مالی مبلغ را پرداخت می‌کند.");
        await app.Drive(id);
        Assert.Empty(app.Ai.Calls);
        async Task<Dictionary<string, string?>> Said() => (await d.Client.Read(id))["preview"]!["steps"]!.AsArray().ToDictionary(s => s!["name"]!.GetValue<string>(), s => s!["said"]?.GetValue<string>());
        var said = await Said();
        Assert.Equal("تا ۱۰ میلیون تومان را رئیس شعبه تأیید می‌کند و بیشتر از آن را مدیر مالی", said["تأیید مدیر مالی"]);
        Assert.Equal("اداره مالی مبلغ را پرداخت می‌کند", said["پرداخت مبلغ"]);

        await d.Client.Answer(id, new { instruction = "پس از پرداخت، کارشناس حقوقی نتیجه را بررسی کند." });
        await app.Drive(id);
        Assert.Empty(app.Ai.Calls);
        Assert.Contains("پس از پرداخت، کارشناس حقوقی نتیجه را بررسی کند", (await Said()).Values);
    }

    [DbFact]
    public async Task An_instruction_changes_a_read_plan_in_place()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        Assert.Equal(200, (await d.Client.Answer(id, new { instruction = "پس از تأیید مدیر، کارشناس حقوقی هم درخواست را تأیید کند." })).Status);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Empty(app.Ai.Calls);
        // the steps that were there keep their ids: the answers given about them still are about them
        Assert.Equal([("s1", "initiatorManager"), ("s3", "role"), ("s2", "role")], Plan.Steps.Select(s => (s.Id, s.Actor!.Kind)));
        Assert.Equal("کارشناس حقوقی", Plan.Steps[1].Actor!.Name);
        // …and one more, over the first
        await d.Client.Answer(id, new { instruction = "مدیر مستقیم دو روز کاری وقت دارد. تعداد روز را هم نپرس." });
        await app.Drive(id);
        Assert.Empty(app.Ai.Calls);
        Assert.Equal("P2D", Plan.Steps[0].Due);
        Assert.Equal(3, Plan.Steps.Count);
        Assert.Equal(["تاریخ شروع"], Labels(Plan));
    }

    [DbFact]
    public async Task An_instruction_the_rules_cannot_follow_is_the_models_and_is_told_when_it_does_not_help()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        const string instruction = "یک کاری کن که همه چیز جمع‌وجورتر و روان‌تر پیش برود";
        await d.Client.Answer(id, new { instruction });
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        // over the plan that was read, not from the beginning
        var (asked, _) = Assert.Single(app.Ai.Calls, c => c.Caller.Feature == Structure);
        Assert.Contains("پاسخ پیشین تو", Answers.UserText(asked));
        Assert.Contains(instruction, Answers.UserText(asked));
        // its answer (a deadline nobody said) fits the words no better: the read plan stays, and the person knows
        Assert.Null(Plan.Steps[0].Due);
        Assert.Contains((await d.Client.Read(id)).Notes(), n => n.Contains(instruction, StringComparison.Ordinal) && n.Contains("اعمال نشد", StringComparison.Ordinal));
        Assert.DoesNotContain(Forms, app.Ai.Features);
    }

    private const string Either = "کارمند درخواست مرخصی را با تاریخ شروع، تعداد روز و علت مرخصی ثبت می‌کند. رئیس شعبه یا مدیر مالی درخواست را تأیید می‌کند. " +
                                  "کارشناس منابع انسانی آن را در سامانهٔ کارگزینی ثبت می‌کند و شمارهٔ ثبت را وارد می‌کند.";
    private const string Order = "ترتیب کار را جوری بچین که کارگزینی زودتر دست به کار شود";
    private const string Registers = """{"id":"s2","name":"ثبت در سامانهٔ کارگزینی","kind":"task","actor":{"text":"کارشناس منابع انسانی","kind":"role","name":"کارشناس منابع انسانی"},"fills":["شمارهٔ ثبت"]}""";
    private const string Approves = """{"id":"s1","name":"تأیید رئیس شعبه","kind":"approval","actor":{"text":"رئیس شعبه","kind":"role","name":"رئیس شعبه"}}""";

    /// <summary>What the rules could not follow the model did: its plan is kept, with what its JSON has no place for — also when it revises its
    /// own plan and when it repairs it.</summary>
    [DbFact]
    public async Task A_models_plan_that_follows_an_instruction_the_rules_could_not_is_kept()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, Either);
        await app.Drive(id);
        Assert.Empty(app.Ai.Calls);
        Assert.Equal(["s1", "s2"], Plan.Steps.Select(s => s.Id));

        // the three fields of the start are not missed in it: its forms come later
        app.Ai.Responder = (r, c) => Answers.IsStructure(r) ? $$"""{"name":"درخواست مرخصی","steps":[{{Registers}},{{Approves}}]}""" : Answers.Default(r, c);
        await d.Client.Answer(id, new { instruction = Order });
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal(["s2", "s1"], Plan.Steps.Select(s => s.Id));
        Assert.Equal("مدیر مالی", Assert.Single(Plan.Steps[1].Actor!.Or!).Name);
        var view = await d.Client.Read(id);
        Assert.True(view["aiUsed"]!.GetValue<bool>());
        Assert.DoesNotContain(view.Notes(), n => n.Contains("اعمال نشد", StringComparison.Ordinal));

        // its own plan revised, and repaired once
        const string looks = """{"id":"s3","name":"بررسی کارشناس حقوقی","kind":"task","actor":{"text":"کارشناس حقوقی","kind":"role","name":"کارشناس حقوقی"}}""";
        app.Ai.Responder = (r, c) => Answers.IsStructure(r) ? $$"""{"name":"درخواست مرخصی","steps":[{{Registers}},{{looks}},{{Approves}}]}""" : Answers.Default(r, c);
        var compiled = 0;
        app.Compiler.Issues = _ => compiled++ == 0 ? [new ComposerIssue(ComposerIssue.Error, "شرطی خوانده نشد", "s1", "bad_condition")] : [];
        await d.Client.Answer(id, new { instruction = "کارشناس حقوقی هم یک نگاهی بیندازد" });
        await app.Drive(id);
        Assert.True(compiled > 1);
        Assert.Equal(["s2", "s3", "s1"], Plan.Steps.Select(s => s.Id));
        Assert.Equal("مدیر مالی", Assert.Single(Plan.Steps[2].Actor!.Or!).Name);
    }

    /// <summary>A model asked in vain changes no step's id: the answers stay with the steps they are about.</summary>
    [DbFact]
    public async Task The_steps_keep_their_ids_when_a_models_plan_is_not_kept()
    {
        Start();
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        await d.Client.Answer(id, new { instruction = "پس از تأیید مدیر، کارشناس حقوقی هم درخواست را تأیید کند." });
        await app.Drive(id);
        Assert.Equal(["s1", "s3", "s2"], Plan.Steps.Select(s => s.Id));
        await d.Client.Answer(id, new { answers = new[] { new { questionId = "actor:s2", value = "کارشناس کارگزینی" } } });
        await app.Drive(id);
        // an answer that leaves the legal expert out
        app.Ai.Responder = (r, c) => Answers.IsStructure(r) ? $$"""{"name":"درخواست مرخصی","steps":[{{Registers}}]}""" : Answers.Default(r, c);
        await d.Client.Answer(id, new { instruction = "یک کاری کن که همه چیز جمع‌وجورتر و روان‌تر پیش برود" });
        await app.Drive(id);
        Assert.Single(app.Ai.Calls);
        Assert.Equal([("s1", "initiatorManager"), ("s3", "role"), ("s2", "role")], Plan.Steps.Select(s => (s.Id, s.Actor!.Kind)));
        Assert.Equal(1, app.Compiler.Calls[^1].Answers);
    }

    [DbFact]
    public async Task An_answer_about_who_does_a_step_ends_when_somebody_else_does_it()
    {
        Start();
        app.Compiler.Questions = (plan, answers) =>
            [.. PlanParser.Flatten(plan.Steps).Where(s => s.Id == "s2").Select(s => new ComposerQuestion { Id = "actor:s2", Kind = "actor", Text = "؟", About = s.Actor!.Text, AllowText = true, Answer = answers.FirstOrDefault(a => a.QuestionId == "actor:s2")?.Value })];
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        Assert.Equal(200, (await d.Client.Answer(id, new { answers = new[] { new { questionId = "actor:s2", value = "کارشناس کارگزینی" } } })).Status);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        Assert.Equal(1, app.Compiler.Calls[^1].Answers);
        // the answer was about «کارشناس منابع انسانی»
        await d.Client.Answer(id, new { instruction = "ثبت در سامانهٔ کارگزینی را مدیر مالی انجام بدهد." });
        await app.Drive(id);
        Assert.Equal("مدیر مالی", PlanParser.Flatten(Plan.Steps).Single(s => s.Id == "s2").Actor!.Name);
        Assert.Equal(0, app.Compiler.Calls[^1].Answers);
        Assert.Equal(("questions", "done"), await app.Row(id));
        Assert.Empty(app.Ai.Calls);
    }

    // ------------------------------------------------------------------------------------------ the model beside the rules

    private const string Uncertain = "کارمند درخواست وام را با مبلغ وام و علت وام ثبت می‌کند. مدیر مالی درخواست را ظرف دو روز کاری تأیید می‌کند. بعدش پرونده را یک جوری راست‌وریس می‌کنند.";

    [DbFact]
    public async Task Of_two_plans_the_one_that_fits_the_words_better_is_kept()
    {
        Start();
        // the model forgets the deadline and what is entered, and adds a step
        app.Ai.Responder = (r, c) => Answers.IsStructure(r)
            ? """{"name":"وام","steps":[{"id":"s1","name":"تأیید مدیر عامل","kind":"approval","actor":{"text":"مدیر عامل","kind":"role","name":"مدیر عامل"}},{"id":"s2","name":"پرداخت","kind":"task","actor":{"text":"صندوق","kind":"unit","name":"صندوق"},"due":"P9D"},{"id":"s3","name":"مبلغ وام زیاد؟","kind":"decision","branches":[{"name":"زیاد","when":{"field":"مبلغ وام","op":"gt","value":"5"},"steps":[{"id":"s4","name":"بررسی","kind":"task","actor":{"text":"صندوق","kind":"unit","name":"صندوق"}}]}]}]}"""
            : Answers.Default(r, c);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, Uncertain);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        // nothing is told of the plan that was not kept, nor is the one that was said to be a model's
        Assert.NotEmpty(PlanParser.Structure(System.Text.Json.Nodes.JsonNode.Parse(app.Ai.Responder!(app.Ai.Calls[0].Request, app.Ai.Calls[0].Caller))).Notes);
        var told = await d.Client.Read(id);
        Assert.DoesNotContain(told.Notes(), n => n.Contains("مبلغ وام زیاد", StringComparison.Ordinal));
        Assert.False(told["aiUsed"]?.GetValue<bool>() ?? false);
        Assert.Equal([Structure], app.Ai.Features);
        Assert.Equal(("مدیر مالی", "P2D"), (Assert.Single(Plan.Steps).Actor!.Name, Plan.Steps[0].Due));
        Assert.Contains((await d.Client.Read(id)).Notes(), n => n.Contains("راست‌وریس", StringComparison.Ordinal));
        // weighed once: a later instruction the rules follow needs no model any more
        await d.Client.Answer(id, new { instruction = "مدیر مالی سه روز کاری وقت دارد." });
        await app.Drive(id);
        Assert.Equal([Structure], app.Ai.Features);
        Assert.Equal("P3D", Assert.Single(Plan.Steps).Due);
    }

    /// <summary>A case a model writes for a field («when»: asked only then) hides it from everybody else: it stands where a sentence of the text says it beside the field, and is left out and
    /// told where none does — here the rules read nothing of the text, so that all of it is the model's.</summary>
    [DbFact]
    public async Task A_case_a_model_writes_for_a_field_is_held_to_the_text()
    {
        Start();
        app.Rules = false;
        app.Ai.Responder = (r, c) => Answers.IsStructure(r) ? """{"name":"درخواست مرخصی","steps":[{"id":"s1","name":"تأیید مدیر مستقیم","kind":"approval","actor":{"text":"مدیر مستقیم","kind":"initiatorManager"}}]}"""
            : Answers.IsForms(r) ? """
              {"forms":[{"ref":"case","title":"فرم مرخصی","role":"case","sections":[{"fields":[
                {"label":"نوع مرخصی","type":"select","required":true,"step":"start","options":["استحقاقی","استعلاجی"]},
                {"label":"شماره حساب","type":"text","required":true,"step":"start","when":"[نوع مرخصی] = استحقاقی"},
                {"label":"گواهی پزشک","type":"file","required":true,"step":"start","when":"[نوع مرخصی] = استعلاجی"}]}]}]}
              """ : Answers.Default(r, c);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, "کارمند نوع مرخصی (استحقاقی، استعلاجی) و شماره حساب را وارد می‌کند. اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند. مدیر مستقیم تأیید می‌کند.");
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        var fields = Plan.Forms.SelectMany(f => f.Sections).SelectMany(x => x.Fields).ToDictionary(f => f.Label);
        Assert.Equal((null, true), (fields["شماره حساب"].When, fields["شماره حساب"].Required));
        Assert.Equal("[نوع مرخصی] = استعلاجی", fields["گواهی پزشک"].When);
        var notes = (await d.Client.Read(id)).Notes();
        Assert.Contains(notes, n => n.Contains("شرط پرسیدن «شماره حساب»", StringComparison.Ordinal));
        Assert.DoesNotContain(notes, n => n.Contains("شرط پرسیدن «گواهی پزشک»", StringComparison.Ordinal));
    }

    [DbFact]
    public async Task What_the_person_did_not_say_is_taken_out_of_a_models_plan()
    {
        Start();
        // a text the rules cannot read: the model's plan is used, held to the words
        app.Rules = false;
        app.Ai.Responder = (r, c) => Answers.IsStructure(r)
            ? """
              {"name":"درخواست مرخصی","caseDue":"P30D","steps":[
                {"id":"s1","name":"تأیید مدیر مستقیم","kind":"approval","actor":{"text":"مدیر مستقیم","kind":"initiatorManager"},"due":"P2D"},
                {"id":"s2","name":"ثبت در سامانهٔ کارگزینی","kind":"task","actor":{"text":"کارشناس منابع انسانی","kind":"role","name":"کارشناس منابع انسانی"},"fills":["شمارهٔ ثبت"],"onlyIf":{"field":"تعداد روز","op":"gt","value":"10"}},
                {"id":"s3","name":"پیامک به کارمند","kind":"notify","notice":{"to":{"text":"کارمند","kind":"initiator"},"channel":"sms","message":"ثبت شد"}}
              ]}
              """
            : Answers.Default(r, c);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        var steps = PlanParser.Flatten(Plan.Steps).ToList();
        Assert.Equal(["s1", "s2"], steps.Select(s => s.Id));
        Assert.All(steps, s => Assert.True(s.Due is null && s.OnlyIf is null));
        Assert.Null(Plan.CaseDue);
        Assert.Contains((await d.Client.Read(id)).Notes(), n => n.StartsWith("هوش مصنوعی این‌ها را هم نوشته بود", StringComparison.Ordinal));
    }

    [DbFact]
    public async Task Only_what_the_text_leaves_open_is_asked_for_a_read_plan()
    {
        Start();
        const string text = "مدیر مستقیم موافقت می‌کند. سپس کارشناس منابع انسانی کارت را صادر می‌کند.";
        app.Ai.Responder = (r, c) => ReferenceEquals(r.JsonSchema, ComposerAgents.MissingSchema)
            ? """{"name":"صدور کارت","fields":[{"label":"علت درخواست","type":"textarea"},{"label":"تاریخ درخواست","type":"date"}]}"""
            : Answers.Default(r, c);
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, text);
        await app.Drive(id);
        Assert.Equal(("ready", "done"), await app.Row(id));
        var (asked, _) = Assert.Single(app.Ai.Calls);
        Assert.Same(ComposerAgents.MissingSchema, asked.JsonSchema);
        Assert.Equal("صدور کارت", Plan.Name);
        Assert.Contains("علت درخواست", Labels(Plan));
        Assert.Contains("شرح درخواست", Labels(Plan));
        // what a model proposes is said to be a proposal, and asks nobody for anything
        Assert.False(PlanParser.FindField(Plan, "علت درخواست")!.Required);
        Assert.Contains((await d.Client.Read(id)).Notes(), n => n.Contains("علت درخواست", StringComparison.Ordinal));

        // «هر کدام را نمی‌خواهید بگویید تا برداشته شود»: one goes, another comes, the others and the name stay; the model is not asked again
        await d.Client.Answer(id, new { instruction = "فیلد تاریخ درخواست را بردار" });
        await app.Drive(id);
        Assert.Equal(["شرح درخواست", "علت درخواست"], Labels(Plan));
        await d.Client.Answer(id, new { instruction = "فیلد شماره حساب را هم به فرم آغاز اضافه کن" });
        await app.Drive(id);
        Assert.Equal(["شرح درخواست", "علت درخواست", "شماره حساب"], Labels(Plan));
        Assert.Equal(("textarea", false), (PlanParser.FindField(Plan, "علت درخواست")!.Type, PlanParser.FindField(Plan, "علت درخواست")!.Required));
        Assert.Equal("صدور کارت", Plan.Name);
        Assert.Single(app.Ai.Calls);
        var after = (await d.Client.Read(id)).Notes();
        Assert.Contains(after, n => n.Contains("پیشنهاد هوش مصنوعی", StringComparison.Ordinal) && !n.Contains("تاریخ درخواست", StringComparison.Ordinal));
        Assert.DoesNotContain(after, n => n.Contains("اعمال نشد", StringComparison.Ordinal));

        // without a model: a plain name and a place to write
        Start();
        app.Ai.Available = false;
        var alone = await d.Client.Compose(d.Workspace, text);
        await app.Drive(alone);
        Assert.Equal(("ready", "done"), await app.Row(alone));
        Assert.Equal("فرایند پیشنهادی", Plan.Name);
        Assert.Equal(["شرح درخواست"], Labels(Plan));
        Assert.Contains(ComposerPipeline.NoStartNote, (await d.Client.Read(alone)).Notes());
        // what the person adds stands beside it
        await d.Client.Answer(alone, new { instruction = "فیلد شماره حساب را هم به فرم آغاز اضافه کن" });
        await app.Drive(alone);
        Assert.Equal(["شرح درخواست", "شماره حساب"], Labels(Plan));
    }

    /// <summary>«اگر دیر شد به مدیرش اطلاع داده شود»: the engine finds the manager of whoever is late, so the plan names nobody and nothing of the text is left out: no model is asked for the structure,
    /// and nobody is told that the sentence is not in the process.</summary>
    [DbTheory]
    [InlineData("اگر دیر شد به مدیرش اطلاع داده شود.")]
    [InlineData("اگر تا ۷ روز انجام نداد به مدیر او خبر داده شود.")]
    [InlineData("یک روز قبل از پایان مهلت به مدیرش یادآوری شود.")]
    public async Task A_notice_to_the_manager_of_whoever_is_late_is_read_whole(string late)
    {
        app.Reset();
        foreach (var n in Evaluation.ReadingEvaluationTests.Names) app.Directory.Named.Add((n.Kind, n.Name));
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, $"کارمند درخواست خرید را ثبت می‌کند. کارشناس مالی ظرف ۵ روز بررسی می‌کند. {late} بعد کارپرداز خرید می‌کند.");
        await app.Drive(id);
        Assert.DoesNotContain(Structure, app.Ai.Features);
        Assert.DoesNotContain((await d.Client.Read(id)).Notes(), n => n.Contains("در فرایند نیامده است", StringComparison.Ordinal));
        Assert.True(Plan.Steps[0].Escalation is { Action: "notify", To: null } || Plan.Steps[0].Reminders is [{ Manager: true, To: null }]);
    }

    /// <summary>The manager of whoever is late is no other manager the text names: one who approves is missed where the plan leaves them out.</summary>
    [Fact]
    public void A_manager_who_does_something_is_still_missed()
    {
        var reading = new ProcessReading("کارمند درخواست خرید را ثبت می‌کند. مدیر مستقیم تأیید می‌کند. کارشناس مالی ظرف ۵ روز بررسی می‌کند. اگر دیر شد به مدیرش اطلاع داده شود.", [], Evaluation.ReadingEvaluationTests.Names);
        var plan = ReadingPlanner.Make(reading)!.Plan;
        var evidence = new TextEvidence(reading);
        Assert.Empty(evidence.Missing(plan, []));
        plan.Steps.RemoveAt(0);
        Assert.Contains("مدیر مستقیم", Assert.Single(evidence.Missing(plan, [])).Words);
    }

    /// <summary>
    /// The start form asks for «شرح درخواست» alone. That the text does not say what is entered is told only where it does not: what whoever starts enters at a later step of theirs is named, and
    /// where, and so is a start that names something no field was read from.
    /// </summary>
    [DbTheory]
    [InlineData("مدیر مستقیم درخواست مأموریت را تأیید می‌کند. سپس کارشناس منابع انسانی حکم مأموریت را صادر می‌کند. در پایان کارمند شماره بلیت و تاریخ بازگشت را ثبت می‌کند.", "«شماره بلیت» و «تاریخ بازگشت» را آغازکننده بعدتر")]
    [InlineData("کارمند با مراجعه به دبیرخانه درخواست خود را تحویل می‌دهد. مدیر مالی تأیید می‌کند.", "از «کارمند با مراجعه به دبیرخانه درخواست خود را تحویل می‌دهد» فیلدی برای آغاز خوانده نشد")]
    [InlineData("کارمند درخواست خود را ثبت می‌کند. مدیر مستقیم تأیید می‌کند.", null)]
    public async Task That_the_text_says_nothing_of_the_start_is_told_only_where_it_does_not(string text, string? told)
    {
        Start();
        app.Ai.Available = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, text);
        await app.Drive(id);
        Assert.Contains("شرح درخواست", Labels(Plan));
        var notes = (await d.Client.Read(id)).Notes();
        Assert.Equal(told is null, notes.Contains(ComposerPipeline.NoStartNote));
        var note = Assert.Single(notes, n => n.Contains("«شرح درخواست» گذاشته شد", StringComparison.Ordinal));
        if (told is not null) Assert.Contains(told, note);
    }

    /// <summary>What the applicant enters is named, first or last, with a verb or without: whatever is read of it, the text is not said to be silent.</summary>
    [DbTheory]
    [InlineData("مدیر مستقیم درخواست مأموریت را تأیید می‌کند. سپس کارشناس منابع انسانی حکم مأموریت را صادر می‌کند. درخواست را خود کارمند با مقصد و تاریخ شروع مأموریت ثبت می‌کند.")]
    [InlineData("ثبت درخواست تنخواه توسط کارمند با مبلغ و شرح هزینه است. مدیر مستقیم او تأیید می‌کند. مدیر مالی مبلغ را پرداخت می‌کند.")]
    [InlineData("اگر مبلغ خرید بیشتر از ۱۰ میلیون تومان باشد مدیر مالی تأیید می‌کند وگرنه رئیس شعبه. کارمند شعبه شرح خرید و مبلغ خرید را ثبت می‌کند.")]
    public async Task A_text_that_names_what_the_applicant_enters_is_not_said_to_be_silent(string text)
    {
        Start();
        app.Ai.Available = false;
        var d = await app.Designer();
        var id = await d.Client.Compose(d.Workspace, text);
        await app.Drive(id);
        Assert.DoesNotContain((await d.Client.Read(id)).Notes(), n => n.StartsWith("شرح نمی‌گوید در آغاز", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------------------------------ whatever is written

    /// <summary>A directory that fails while the text is read.</summary>
    private sealed class Failing : IComposerDirectory
    {
        public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) => throw new InvalidOperationException("no element");
    }

    /// <summary>A directory that knows two roles.</summary>
    private sealed class Two : IComposerDirectory
    {
        public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DirectoryHint>>([new DirectoryHint("role", "رئیس شعبه", null), new DirectoryHint("role", "مدیر مالی", null)]);
    }

    /// <summary>A number no amount has — an account's digits after «بیش از», a scale said again and again — is no amount, never an error.</summary>
    [Theory]
    [InlineData("۷۹۲۲۸۱۶۲۵۱۴۲۶۴۳۳۷۵۹۳۵۴۳۹۵۰۳۳۵ تومان")]
    [InlineData("۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹ تومان")]
    [InlineData("۵ هزار میلیارد میلیارد میلیارد میلیارد میلیارد ریال")]
    public async Task A_number_too_large_to_be_an_amount_breaks_nothing(string amount)
    {
        var reader = new ComposerReader(new Two(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        var text = $"کارمند درخواست وام را با مبلغ وام ثبت می‌کند. رئیس شعبه تأیید می‌کند. اگر مبلغ وام بیش از {amount} باشد مدیر مالی هم تأیید می‌کند.";
        var read = await reader.Read(who, text, [], null, null, new CatalogSnapshot());
        Assert.NotNull(read);
        Assert.False(read.Sure);
        await reader.Hold(who, read.Plan, text, [$"اگر مبلغ وام بیش از {amount} بود مدیر مالی هم تأیید کند."]);
    }

    /// <summary>«اگر بیشتر از ده روز بود» where the first and the last day are entered: how many they are is counted, and nobody is asked for it.</summary>
    [Theory]
    [InlineData("تاریخ شروع، تاریخ پایان و علت", "اگر بیشتر از ده روز بود", "تعداد روز", "[تاریخ پایان] - [تاریخ شروع] + 1")]
    [InlineData("مقصد، تاریخ رفت و تاریخ برگشت", "اگر مدت آن بیشتر از یک هفته باشد", "مدت", "[تاریخ برگشت] - [تاریخ رفت] + 1")]
    [InlineData("تاریخ شروع و علت", "اگر بیشتر از ده روز بود", "تعداد روز", null)]
    [InlineData("تاریخ تولد، تاریخ استخدام و علت", "اگر بیشتر از ده روز بود", "تعداد روز", null)]
    public async Task Days_between_two_dates_are_counted_where_a_condition_compares_them(string entered, string when, string label, string? formula)
    {
        var reader = new ComposerReader(new Two(), NullLogger<ComposerReader>.Instance);
        var read = await reader.Read(ComposerTestApp.Ctx(Guid.NewGuid(), "someone"), $"کارمند درخواست را با {entered} ثبت می‌کند. رئیس شعبه تأیید می‌کند. {when} مدیر مالی هم تأیید می‌کند.", [], null, null, new CatalogSnapshot());
        Assert.NotNull(read);
        Assert.Equal(label, read.Plan.Steps[1].OnlyIf!.Field);
        var field = PlanParser.FindField(read.Plan, label);
        Assert.Equal(formula, field?.Formula);
        Assert.Equal(formula is not null, read.Notes.Any(n => n.Contains($"«{label}» در شرح مقایسه می‌شود", StringComparison.Ordinal)));
        Assert.Equal(formula is null, read.Notes.Any(n => n.Contains($"شرح نمی‌گوید چه کسی «{label}» را وارد می‌کند", StringComparison.Ordinal)));
        if (formula is null) return;
        // (right after the date that ends them)
        var fields = read.Plan.Forms[0].Sections[0].Fields;
        Assert.Equal(formula.Split(" - ")[0].Trim('[', ']'), fields[fields.IndexOf(field!) - 1].Label);
        Assert.False(field!.Required);
        // (the unit it is compared in is said where its name does not say it)
        Assert.Equal(label.Contains("روز") ? null : "خودکار حساب می‌شود، به روز", field.Help);
    }

    /// <summary>«اگر افزایش اجاره بیش از ۲۵ درصد باشد» where what it is and what is asked for are entered: by how much is worked out.</summary>
    [Theory]
    [InlineData("اجاره فعلی و اجاره پیشنهادی مالک", "افزایش اجاره بیش از ۲۵ درصد", "درصد افزایش اجاره", "([اجاره پیشنهادی مالک] - [اجاره فعلی]) / [اجاره فعلی] * 100")]
    [InlineData("قیمت قبلی و قیمت جدید", "کاهش قیمت بیش از ۱۰ درصد", "درصد کاهش قیمت", "([قیمت قبلی] - [قیمت جدید]) / [قیمت قبلی] * 100")]
    [InlineData("سقف فعلی و سقف درخواستی", "سقف بیش از ۲۰ درصد افزایش داشته", "درصد افزایش سقف", "([سقف درخواستی] - [سقف فعلی]) / [سقف فعلی] * 100")]
    [InlineData("قیمت قبلی و قیمت جدید", "قیمت جدید بیش از ۱۰ درصد گران‌تر شده", "درصد افزایش قیمت جدید", "([قیمت جدید] - [قیمت قبلی]) / [قیمت قبلی] * 100")]
    [InlineData("اجاره فعلی و نام مالک", "افزایش اجاره بیش از ۲۵ درصد", "درصد افزایش اجاره", null)]
    public async Task By_how_much_a_number_rises_is_worked_out_where_a_condition_compares_it(string entered, string when, string label, string? formula)
    {
        var reader = new ComposerReader(new Two(), NullLogger<ComposerReader>.Instance);
        var read = await reader.Read(ComposerTestApp.Ctx(Guid.NewGuid(), "someone"), $"کارمند درخواست را با {entered} ثبت می‌کند. رئیس شعبه تأیید می‌کند. اگر {when} باشد مدیر مالی هم تأیید می‌کند.", [], null, null, new CatalogSnapshot());
        Assert.NotNull(read);
        Assert.Equal(label, read.Plan.Steps[1].OnlyIf!.Field);
        Assert.Equal(formula, PlanParser.FindField(read.Plan, label)?.Formula);
        Assert.Equal(formula is not null, read.Notes.Any(n => n.Contains($"«{label}» در شرح مقایسه می‌شود", StringComparison.Ordinal)));
        Assert.Equal(formula is null, read.Notes.Any(n => n.Contains($"شرح نمی‌گوید چه کسی «{label}» را وارد می‌کند", StringComparison.Ordinal)));
    }

    /// <summary>What a model says of times stays only where the text says it: a day of the case by its own name, what comes of being late only where being late is spoken of.</summary>
    [Fact]
    public async Task A_day_and_what_comes_of_being_late_stay_only_where_the_text_says_them()
    {
        var reader = new ComposerReader(new Two(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        PlanStep Step(string id, string? due, string? late = null) => new() { Id = id, Name = id, Kind = StepKinds.Task, Actor = new PlanActor { Text = "رئیس شعبه", Kind = ActorKinds.Role, Name = "رئیس شعبه" }, Due = due, Escalation = late is null ? null : new PlanEscalation { Action = late } };
        async Task<(ComposerPlan Plan, List<string> Dropped)> Held(string text, params PlanStep[] steps)
        {
            var plan = new ComposerPlan { Name = "الف", Steps = [.. steps] };
            return (plan, [.. (await reader.Hold(who, plan, text, [])).Dropped]);
        }
        var (plan, dropped) = await Held("کارمند عنوان سفر و تاریخ سفر را ثبت می‌کند. رئیس شعبه تا سه روز قبل از تاریخ سفر تأیید می‌کند.", Step("s1", "[تاریخ سفر] - P3D"), Step("s2", "[تاریخ سفر]"), Step("s3", "[تاریخ خرید] - P3D"), Step("s4", "P3D", "end"));
        Assert.Equal(["[تاریخ سفر] - P3D", null, null, null], plan.Steps.Select(s => s.Due));
        Assert.Null(plan.Steps[3].Escalation);
        Assert.Contains("مهلت «s2»", dropped);
        Assert.Contains("پیگیری «s4»", dropped);
        (plan, dropped) = await Held("کارمند عنوان سفر را ثبت می‌کند. رئیس شعبه ظرف سه روز تأیید می‌کند. اگر مهلت گذشت درخواست خودکار رد شود.", Step("s1", "P3D", "end"));
        Assert.Equal(("P3D", "end"), (plan.Steps[0].Due, plan.Steps[0].Escalation!.Action));
        Assert.Empty(dropped);
    }

    [Fact]
    public async Task A_text_the_rules_stumble_over_is_one_they_do_not_read()
    {
        var reader = new ComposerReader(new Failing(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        Assert.Null(await reader.Read(who, Answers.Description, [], null, null, new CatalogSnapshot()));
        var plan = new ComposerPlan { Name = "الف", CaseDue = "P1D" };
        var held = await reader.Hold(who, plan, Answers.Description, []);
        Assert.Empty(held.Dropped);
        Assert.Equal("P1D", plan.CaseDue);
    }
}
