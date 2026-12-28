using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>«رئیس شعبه یا معاون شعبه» as one step of whoever takes it first, and «اگر مدیر مالی رد کرد، به رئیس شعبه برگردد»: a refusal that goes back
/// further than the step before.</summary>
public class OneOfSeveralTests
{
    private static readonly PlanField Amount = Field("مبلغ", "currency", true, "start");

    private static PlanActor Either(PlanActor one, params PlanActor[] others) { one.Or = [.. others]; return one; }

    private static JsonObject NearInitiator(string id) => new() { ["rule"] = "initiatorRole", ["roleId"] = id, ["roleName"] = id };

    private static FakeDirectory Bank() => Directory().Name("رئیس شعبه", NearInitiator("0190a000-0000-7000-8000-0000000000c2")).Name("معاون شعبه", NearInitiator("0190a000-0000-7000-8000-0000000000c3"));

    [Fact]
    public async Task People_and_roles_of_one_unit_go_in_one_rule()
    {
        var c = await Compile(Plan("خرید", [Approval("s1", "تأیید", Either(Role("کارشناس اعتبارات"), Person("احمدی")))], Amount));
        Clean(c);
        var rule = Model(c).Nodes["Activity_s1"].Config["assignment"]!.AsObject();
        Assert.Equal("candidates", rule["rule"]!.GetValue<string>());
        Assert.Equal(["role", "user"], rule["principals"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
        Assert.Equal("سمت کارشناس اعتبارات (ادارهٔ اعتبارات) یا احمد احمدی", Step(c, "s1").Actor);
    }

    [Fact]
    public async Task Rules_the_engine_cannot_join_are_asked_about_and_the_first_stands_until_then()
    {
        var plan = Plan("خرید", [Approval("s1", "تأیید", Either(Role("رئیس شعبه"), Role("معاون شعبه")))], Amount);
        var c = await Compile(plan, directory: Bank());
        Assert.False(c.HasErrors, Describe(c));
        var question = Assert.Single(c.Questions);
        Assert.Equal(("actor:s1", false), (question.Id, question.Required));
        Assert.Contains("رئیس شعبه یا معاون شعبه", question.Text);
        Assert.Equal(["role:0190a000-0000-7000-8000-0000000000c2", "role:0190a000-0000-7000-8000-0000000000c3"], question.Options.Select(o => o.Value));
        Assert.Equal("0190a000-0000-7000-8000-0000000000c2", Model(c).Nodes["Activity_s1"].Config["assignment"]!["roleId"]!.GetValue<string>());
        // the other is not lost silently
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "s1" && i.Message.Contains("معاون شعبه"));
        // answered, the question's answer alone decides
        var answered = await Compile(plan, directory: Bank(), answers: [Answer("actor:s1", "user:" + Ahmadi)]);
        Clean(answered);
        Assert.Equal("user", Model(answered).Nodes["Activity_s1"].Config["assignment"]!["rule"]!.GetValue<string>());
    }

    [Fact]
    public async Task Somebody_of_them_nobody_was_found_for_is_asked_about_with_the_others()
    {
        var c = await Compile(Plan("خرید", [Approval("s1", "تأیید", Either(Role("رئیس شعبه"), Role("سرپرست ناشناس")))], Amount), directory: Bank());
        var question = Assert.Single(c.Questions);
        Assert.Contains("«سرپرست ناشناس» پیدا نشد", question.Text);
        Assert.Contains(question.Options, o => o.Value == "role:0190a000-0000-7000-8000-0000000000c2");
        Assert.Contains(question.Options, o => o.Value == "user:" + Ahmadi);
    }

    [Fact]
    public async Task A_notice_to_one_or_the_other_reaches_both()
    {
        var notice = new PlanStep { Id = "n", Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = Either(Role("کارشناس اعتبارات"), Person("احمدی")) } };
        var c = await Compile(Plan("خرید", [Approval("s1", "تأیید", Person("احمدی")), notice], Amount));
        Clean(c);
        Assert.Equal(["role", "user"], Model(c).Nodes["Activity_n"].Config["connector"]!["to"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
    }

    /// <summary>An answer that names nobody is no answer: the question stands and says so, and nobody the text names is dropped.</summary>
    [Fact]
    public async Task An_answer_that_names_nobody_leaves_the_question_standing()
    {
        var plan = Plan("خرید", [Approval("s1", "تأیید", Either(Role("رئیس شعبه"), Role("معاون شعبه")))], Amount);
        var c = await Compile(plan, directory: Bank(), answers: [Answer("actor:s1", "آقای ناشناس")]);
        Assert.False(c.HasErrors, Describe(c));
        var question = Assert.Single(c.Questions);
        Assert.Contains("«آقای ناشناس» هم پیدا نشد", question.Text);
        Assert.Contains("رئیس شعبه یا معاون شعبه", question.Text);
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "s1" && i.Message.Contains("معاون شعبه"));
    }

    private static PlanStep Late(PlanStep step, string action, PlanActor to) { step.Due = "P2D"; step.Escalation = new PlanEscalation { Action = action, To = to }; return step; }

    /// <summary>«اگر مهلت گذشت به کارمند و مدیر مالی اطلاع داده شود»: each of them hears.</summary>
    [Fact]
    public async Task A_late_step_is_told_to_each_of_those_named()
    {
        var c = await Compile(Plan("خرید", [Late(Approval("s1", "تأیید", Person("احمدی")), "notify", Either(Initiator(), Role("کارشناس اعتبارات")))], Amount));
        Clean(c);
        var levels = Model(c).Nodes["Activity_s1"].Config["escalations"]!.AsArray();
        Assert.Equal(["initiator", "candidates"], levels.Select(l => l!["to"]!["rule"]!.GetValue<string>()));
        Assert.All(levels, l => Assert.Equal(("notify", "deadline"), (l!["action"]!.GetValue<string>(), l["on"]!.GetValue<string>())));
    }

    [Fact]
    public async Task A_late_step_is_handed_to_whoever_of_those_named_takes_it()
    {
        var c = await Compile(Plan("خرید", [Late(Approval("s1", "تأیید", Person("احمدی")), "reassign", Either(Role("کارشناس اعتبارات"), Person("احمدی")))], Amount));
        Clean(c);
        var to = Assert.Single(Model(c).Nodes["Activity_s1"].Config["escalations"]!.AsArray())!["to"]!;
        Assert.Equal(["role", "user"], to["principals"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
        // two rules the engine cannot join: it is asked which, and nobody is lost silently
        var asked = await Compile(Plan("خرید", [Late(Approval("s1", "تأیید", Person("احمدی")), "reassign", Either(Role("رئیس شعبه"), Role("معاون شعبه")))], Amount), directory: Bank());
        Assert.Equal("actor:s1.escalation", Assert.Single(asked.Questions).Id);
        Assert.Contains(asked.Issues, i => i.Severity == ComposerIssue.Warning && i.Message.Contains("معاون شعبه"));
    }

    /// <summary>Somebody only the case knows (whoever did an earlier step) beside a role: who is not reached is told, not lost.</summary>
    [Fact]
    public async Task A_notice_that_cannot_reach_all_of_those_named_says_so()
    {
        static PlanStep Tells(params PlanActor[] to) => new() { Id = "n", Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = Either(to[0], to[1..]) } };
        var c = await Compile(Plan("خرید", [Approval("s1", "تأیید", Manager()), Tells(Manager(), Role("کارشناس اعتبارات"))], Amount));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "n" && i.Message.Contains("مدیر آغازکننده") && i.Message.Contains("جدا"));
        // one nobody was found for is asked about; the answer is theirs alone
        var plan = Plan("خرید", [Approval("s1", "تأیید", Person("احمدی")), Tells(Role("کارشناس اعتبارات"), Role("دبیرخانهٔ ناشناس"))], Amount);
        Assert.Equal("actor:n", Assert.Single((await Compile(plan)).Questions).Id);
        var answered = await Compile(plan, answers: [Answer("actor:n", "user:" + Ahmadi)]);
        Clean(answered);
        Assert.Equal(["role", "user"], Model(answered).Nodes["Activity_n"].Config["connector"]!["to"]!.AsArray().Select(p => p!["type"]!.GetValue<string>()));
    }

    /// <summary>
    /// «الف یا ب یا …» of more than eight, for a step, a notice and a late step: each costs lookups in the directory, and the plan's cap of
    /// steps does not bound how many one sentence names (four hundred took a minute in an organisation of thirty thousand). Eight are asked
    /// about, each once, and the rest are told.
    /// </summary>
    [Fact]
    public async Task Of_many_named_the_directory_is_asked_about_eight_each_once_and_the_rest_are_told()
    {
        static PlanActor Many() => Either(Person("احمدی"), [Role("کارشناس اعتبارات"), Person("احمدی"), new PlanActor { Text = "احمدی", Kind = ActorKinds.Person, Name = "احمدی" },
            .. Enumerable.Range(1, 40).Select(i => Person("ناشناس " + i))]);
        var notice = new PlanStep { Id = "n", Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = Many() } };
        var directory = Directory();
        var c = await Compile(Plan("خرید", [Approval("s1", "تأیید", Many()), notice, Late(Approval("s2", "تأیید مالی", Person("احمدی")), "notify", Many()),
            Late(Approval("s3", "تأیید نهایی", Person("احمدی")), "reassign", Many())], Amount), directory: directory);
        Assert.False(c.HasErrors, Describe(c));
        List<string> Asked(string step) => [.. directory.Calls.Where(x => x.Context.StepId == step && x.Context.Answer is null).Select(x => x.Actor.Name ?? x.Actor.Text)];
        string[] eight = ["احمدی", "کارشناس اعتبارات", .. Enumerable.Range(1, 6).Select(i => "ناشناس " + i)];
        Assert.Equal(eight, Asked("s1"));
        Assert.Equal(eight, Asked("s3.escalation"));
        // (a notice asks again about the first nobody was found for, to put its question)
        Assert.Equal(eight, Asked("n").Distinct());
        Assert.Equal(eight, Asked("s2.escalation").Distinct());
        foreach (var (step, name) in new[] { ("s1", "تأیید"), ("n", "اطلاع"), ("s2", "تأیید مالی"), ("s3", "تأیید نهایی") })
            Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == step && i.Message.Contains($"«{name}» ۴۲ نفر") && i.Message.Contains("۸ نفرِ نخست"));
        Assert.Equal("احمد احمدی", Model(c).Nodes["Activity_s1"].Config["assignment"]!["principals"]![0]!["name"]!.GetValue<string>());
    }

    private static ComposerPlan Three(string? to, PlanStep? between = null) => Plan("خرید",
        [Approval("s1", "تأیید رئیس", Person("احمدی")), between ?? Task("s2", "بررسی", Person("احمدی")), new PlanStep { Id = "s3", Name = "تأیید مالی", Kind = StepKinds.Approval, Actor = Person("احمدی"), OnReject = "previous", RejectTo = to }], Amount);

    [Fact]
    public async Task A_refusal_goes_back_to_the_step_it_names()
    {
        var c = await Compile(Three("s1"));
        Clean(c);
        FlowTo(Model(c), "Gateway_s3_outcome", "Activity_s1");
        Assert.DoesNotContain(Out(Model(c), "Gateway_s3_outcome"), f => f.Target == "Activity_s2");
        FlowTo(Model(await Compile(Three(null))), "Gateway_s3_outcome", "Activity_s2");
    }

    [Theory]
    [InlineData("s9")]
    [InlineData("s3")]
    [InlineData("x")]
    public async Task A_step_it_does_not_come_past_is_told_and_the_one_before_is_taken(string to)
    {
        // x is done on one branch only: the case may never have been there
        var decision = new PlanStep
        {
            Id = "s2", Name = "مبلغ؟", Kind = StepKinds.Decision,
            Branches = [new PlanBranch { When = When("مبلغ", "gt", "۵۰۰ میلیون ریال"), Steps = [Task("x", "نظر ویژه", Person("احمدی"))] }, new PlanBranch { Otherwise = true, Steps = [Task("y", "بررسی", Person("احمدی"))] }],
        };
        var c = await Compile(Three(to, decision));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Contains(c.Issues, i => i.Ref == "s3" && i.Message.Contains("به مرحلهٔ پیش از آن برمی‌گردد"));
        FlowTo(Model(c), "Gateway_s3_outcome", "Gateway_s2");
    }

    [Fact]
    public async Task A_refusal_never_goes_back_out_of_a_parallel_branch()
    {
        var parallel = new PlanStep
        {
            Id = "p", Name = "هم‌زمان", Kind = StepKinds.Parallel,
            Branches = [new PlanBranch { Steps = [Task("a", "بررسی", Person("احمدی")), new PlanStep { Id = "b", Name = "تأیید", Kind = StepKinds.Approval, Actor = Person("احمدی"), OnReject = "previous", RejectTo = "s1" }] }, new PlanBranch { Steps = [Task("z", "کنترل", Person("احمدی"))] }],
        };
        var c = await Compile(Plan("خرید", [Task("s1", "ثبت", Person("احمدی")), parallel], Amount));
        Assert.False(c.HasErrors, Describe(c));
        FlowTo(Model(c), "Gateway_b_outcome", "Activity_a");
    }
}
