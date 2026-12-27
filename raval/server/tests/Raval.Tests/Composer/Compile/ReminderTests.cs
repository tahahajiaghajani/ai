using System.Text.Json.Nodes;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>Messages while a step waits to be done and the levels of its being late (docs/spec/COMPOSER.md §3.4), in the engine's shapes and in the preview's words.</summary>
public class ReminderTests
{
    private static PlanStep Step(string? due, params PlanReminder[] reminders) => new()
    {
        Id = "s1", Name = "بررسی", Kind = StepKinds.Task, Actor = Person("احمدی"), Due = due, Reminders = [.. reminders],
    };

    private static PlanReminder At(string at, PlanActor? to = null, string? every = null) => new() { At = at, To = to, Every = every };

    private static async Task<(Composition Made, FlowNode Node, List<string> Late)> Made(PlanStep step, params PlanField[] fields)
    {
        var c = await Compile(Plan("خرید", [step], fields.Length > 0 ? fields : [Field("شرح")]));
        return (c, Model(c).Node("Activity_s1"), Kit.Step(c, "s1").Late);
    }

    private static string? Text(JsonNode? node, string key) => node?[key]?.ToString();

    [Fact]
    public async Task Before_the_deadline_whoever_has_it_is_warned_then()
    {
        var (c, node, late) = await Made(Step("P5D", At("[مهلت] - P1D")));
        Clean(c);
        Assert.Equal(("P5D", "P1D"), (Text(node.Obj("due"), "duration"), Text(node.Obj("due"), "warnBefore")));
        // (the engine says that the deadline comes near by itself: nothing goes twice)
        Assert.Null(node.Arr("reminders"));
        Assert.Null(node.Arr("escalations"));
        Assert.Equal(["۱ روز کاری پیش از پایان مهلت به انجام‌دهنده یادآوری می‌شود"], late);
    }

    /// <summary>A length of time past the last date there is (a model's plan, a slip of the finger) is told as what is no length of time, wherever it stands, and throws nowhere.</summary>
    [Theory]
    [InlineData("P99999999999D")]
    [InlineData("P20000000D")]
    [InlineData("P3000000Y")]
    public async Task A_length_beyond_any_date_is_refused(string length)
    {
        PlanStep With(Action<PlanStep> set) { var s = Step("P5D"); set(s); return s; }
        foreach (var (step, field) in new (PlanStep, string)[]
                 {
                     (With(s => s.Due = length), "شرح"), (With(s => s.Due = $"[تاریخ سفر] - {length}"), "تاریخ سفر"), (With(s => s.Escalation = new PlanEscalation { After = length, Action = "notify" }), "شرح"),
                     (With(s => s.Reminders = [At($"[مهلت] - {length}")]), "شرح"), (With(s => s.Reminders = [At(length)]), "شرح"), (With(s => s.Reminders = [At("", every: length)]), "شرح"),
                     (new PlanStep { Id = "s1", Name = "انتظار", Kind = StepKinds.Wait, Wait = length }, "شرح"), (new PlanStep { Id = "s1", Name = "انتظار", Kind = StepKinds.Wait, Wait = $"[تاریخ سفر] + {length}" }, "تاریخ سفر"),
                 })
        {
            // (as a model writes it, and as a plan is edited)
            Raval.Modules.Composer.Pipeline.PlanParser.When(step.Due ?? step.Wait);
            var c = await Compile(Plan("خرید", [step], field == "شرح" ? Field("شرح") : Field(field, "date", true, "start")));
            Assert.Contains(c.Issues, i => i is { Severity: ComposerIssue.Error, Code: "bad_duration" });
        }
    }

    [Fact]
    public async Task A_reminder_of_more_than_ten_years_is_refused()
    {
        Assert.Contains((await Compile(Plan("خرید", [Step("P5D", At("[مهلت] - P5000D"))], Field("شرح")))).Issues, i => i.Code == "bad_duration" && i.Message.Contains("از ده سال بیشتر"));
        Assert.DoesNotContain((await Compile(Plan("خرید", [Step("P5000D", At("[مهلت] - P3650D"))], Field("شرح")))).Issues, i => i.Code == "bad_duration");
    }

    [Fact]
    public async Task Before_the_deadline_somebody_else_is_told()
    {
        var (c, node, late) = await Made(Step("P5D", At("[مهلت] - P2D", Role("کارشناس اعتبارات"))));
        Clean(c);
        Assert.Equal("P2D", Text(node.Obj("due"), "warnBefore"));
        var level = Assert.Single(node.Arr("escalations")!);
        Assert.Equal(("goal", "notify", "candidates"), (Text(level, "on"), Text(level, "action"), Text(level!["to"], "rule")));
        Assert.Equal(["۲ روز کاری پیش از پایان مهلت به «کارشناس اعتبارات» خبر داده می‌شود"], late);
    }

    [Fact]
    public async Task Twice_before_the_deadline_the_other_counts_from_the_beginning()
    {
        var (c, node, late) = await Made(Step("P5D", At("[مهلت] - P1D"), At("[مهلت] - P3D"), At("[مهلت] - P3D", Role("کارشناس اعتبارات"))));
        Clean(c);
        Assert.Equal("P1D", Text(node.Obj("due"), "warnBefore"));
        Assert.Equal(("P2D", "true"), (Text(Assert.Single(node.Arr("reminders")!), "after"), Text(node.Arr("reminders")![0], "businessTime")));
        Assert.Equal(("start", "P2D"), (Text(Assert.Single(node.Arr("escalations")!), "on"), Text(node.Arr("escalations")![0], "after")));
        Assert.Equal(3, late.Count);
    }

    [Fact]
    public async Task By_a_date_a_second_one_before_it_is_told_to_be_left_out()
    {
        var (c, node, late) = await Made(Step("[تاریخ تحویل]", At("[مهلت] - P1D"), At("[مهلت] - P3D")), Field("تاریخ تحویل", "date", true, "start"));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Equal("P1D", Text(node.Obj("due"), "warnBefore"));
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Severity == ComposerIssue.Warning && i.Message.Contains("۳ روز کاری پیش از پایان مهلت گذاشته نشد"));
        Assert.Single(late);
    }

    [Theory]
    // as the deadline passes, and past it: a reminder counts from the beginning of the step
    [InlineData("P3D", "[مهلت]", "P3D")]
    [InlineData("P3D", "[مهلت] + P2D", "P5D")]
    [InlineData("P3D", "P2D", "P2D")]
    [InlineData(null, "P2D", "P2D")]
    public async Task So_long_after_it_began(string? due, string at, string after)
    {
        var (c, node, _) = await Made(Step(due, At(at)));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Equal(after, Text(Assert.Single(node.Arr("reminders")!), "after"));
        Assert.Null(Text(node.Obj("due"), "warnBefore"));
    }

    [Fact]
    public async Task Past_a_date_whoever_has_it_is_told_by_a_level_of_their_own()
    {
        var (c, node, _) = await Made(Step("[تاریخ تحویل]", At("[مهلت] + P1D")), Field("تاریخ تحویل", "date", true, "start"));
        Clean(c);
        var level = Assert.Single(node.Arr("escalations")!);
        Assert.Equal(("pastDeadline", "P1D", "notify", "user"), (Text(level, "on"), Text(level, "after"), Text(level, "action"), Text(level!["to"], "rule")));
        Assert.Null(node.Arr("reminders"));
    }

    [Theory]
    [InlineData("", "P1D", "P1D", "هر روز کاری به انجام‌دهنده یادآوری می‌شود")]
    [InlineData("", "PT4H", "PT4H", "هر ۴ ساعت کاری به انجام‌دهنده یادآوری می‌شود")]
    [InlineData("P2D", "P1D", "P2D", "۲ روز کاری پس از رسیدن کار، هر روز کاری به انجام‌دهنده یادآوری می‌شود")]
    [InlineData("[مهلت]", "P1D", "P3D", "در پایان مهلت، هر روز کاری به انجام‌دهنده یادآوری می‌شود")]
    public async Task Again_and_again_until_it_is_done(string at, string every, string after, string text)
    {
        var (c, node, late) = await Made(Step("P3D", At(at, every: every)));
        Clean(c);
        var own = Assert.Single(node.Arr("reminders")!);
        Assert.Equal((after, every, "100"), (Text(own, "after"), Text(own, "repeat"), Text(own, "times")));
        Assert.Equal([text], late);
    }

    [Fact]
    public async Task The_manager_of_whoever_has_it_is_whom_the_engine_tells_where_nobody_is_named()
    {
        var (c, node, late) = await Made(Step("P3D", new PlanReminder { At = "[مهلت] - P1D", Manager = true }));
        Clean(c);
        var level = Assert.Single(node.Arr("escalations")!);
        Assert.Equal("goal", Text(level, "on"));
        Assert.Null(level!["to"]);
        Assert.Equal(["۱ روز کاری پیش از پایان مهلت به مدیر انجام‌دهنده خبر داده می‌شود"], late);
    }

    [Fact]
    public async Task First_a_reminder_then_handed_over()
    {
        var step = Step("P2D", At("[مهلت]"));
        step.Escalation = new PlanEscalation { After = "P2D", Action = "reassign", To = Role("کارشناس اعتبارات") };
        var (c, node, late) = await Made(step);
        Clean(c);
        Assert.Equal("P2D", Text(Assert.Single(node.Arr("reminders")!), "after"));
        var level = Assert.Single(node.Arr("escalations")!);
        Assert.Equal(("pastDeadline", "P2D", "reassign"), (Text(level, "on"), Text(level, "after"), Text(level, "action")));
        Assert.Equal(["اگر ۲ روز کاری از مهلت گذشت، به «کارشناس اعتبارات» سپرده می‌شود", "در پایان مهلت به انجام‌دهنده یادآوری می‌شود"], late);
    }

    [Theory]
    [InlineData(null, "[مهلت] - P1D", "مهلت ندارد")]
    [InlineData("P3D", "[تاریخ جلسه] - P1D", "از رسیدن کار یا از پایان مهلت آن شمرده می‌شود")]
    [InlineData("P3D", "", "گفته نشده یادآوری")]
    public async Task What_cannot_be_sent_is_told(string? due, string at, string says)
    {
        var (c, node, late) = await Made(Step(due, At(at)));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Severity == ComposerIssue.Warning && i.Message.Contains(says));
        Assert.Null(node.Arr("reminders"));
        Assert.Null(node.Arr("escalations"));
        Assert.Empty(late);
    }

    [Fact]
    public async Task Sooner_than_the_step_begins_it_goes_at_once_and_is_told()
    {
        var (c, _, _) = await Made(Step("P2D", At("[مهلت] - P3D")));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Message.Contains("همان ابتدای کار"));
    }

    [Fact]
    public async Task Whoever_is_not_found_is_asked_for_once_and_an_answer_is_theirs()
    {
        var step = Step("P5D", At("[مهلت] - P2D", Role("ناظر")), At("[مهلت]", Role("ناظر")));
        var asked = await Compile(Plan("خرید", [step], Field("شرح")));
        var question = Assert.Single(asked.Questions);
        Assert.Equal("actor:s1.reminder1", question.Id);
        var c = await Compile(Plan("خرید", [step], Field("شرح")), answers: [Answer(question.Id, "user:" + Ahmadi)]);
        Clean(c);
        Assert.All(Model(c).Node("Activity_s1").Arr("escalations")!, e => Assert.Equal("user", Text(e!["to"], "rule")));
    }

    // ------------------------------------------------------------------------------------------ a step closed by itself

    private static PlanStep Closing(PlanStep step, string after = "", string action = "end") { step.Escalation = new PlanEscalation { Action = action, After = after }; return step; }

    /// <summary>«اگر تا ۵ روز تأیید نکرد خودکار رد شود. اگر ۲ روز از مهلت گذشت به بازرس اطلاع داده شود»: the task is taken back by then, and the message would never go. It is not promised, and the person is told.</summary>
    [Theory]
    [InlineData("P5D", "", "[مهلت] + P2D", "end")]
    [InlineData("P5D", "", "[مهلت] + P2D", "continue")]
    [InlineData("P5D", "P1D", "[مهلت] + P2D", "end")]
    [InlineData("P5D", "", "P6D", "end")]
    [InlineData("P5D", "", "P1W", "end")]
    [InlineData(null, "P7D", "P8D", "continue")]
    [InlineData("[تاریخ تحویل]", "", "[مهلت] + P2D", "end")]
    public async Task A_notice_past_the_deadline_of_a_step_that_ends_by_itself_is_not_promised(string? due, string closes, string at, string action)
    {
        foreach (var whom in new[] { Role("کارشناس اعتبارات"), null })
        {
            var (c, node, late) = await Made(Closing(Step(due, At(at, whom)), closes, action), Field("تاریخ تحویل", "date", true, "start"));
            Assert.False(c.HasErrors, Describe(c));
            Assert.Null(node.Arr("escalations"));
            Assert.Null(node.Arr("reminders"));
            Assert.StartsWith("اگر ", Assert.Single(late));
            Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Severity == ComposerIssue.Warning && i.Message.Contains("هرگز فرستاده نمی‌شد") && i.Message.Contains(whom is null ? "انجام‌دهنده" : "«کارشناس اعتبارات»"));
        }
    }

    /// <summary>What comes until the step is closed, or as it is, still goes.</summary>
    [Theory]
    [InlineData("P5D", "", "[مهلت] - P1D")]
    [InlineData("P5D", "", "[مهلت]")]
    [InlineData("P5D", "P3D", "[مهلت] + P2D")]
    [InlineData("P5D", "", "P5D")]
    [InlineData(null, "P7D", "P7D")]
    [InlineData("[تاریخ تحویل]", "", "[مهلت]")]
    public async Task A_notice_until_the_step_is_closed_by_itself_goes(string? due, string closes, string at)
    {
        var (c, node, late) = await Made(Closing(Step(due, At(at, Role("کارشناس اعتبارات"))), closes), Field("تاریخ تحویل", "date", true, "start"));
        Clean(c);
        Assert.Single(node.Arr("escalations")!);
        Assert.Equal(2, late.Count);
        Assert.DoesNotContain(c.Issues, i => i.Severity == ComposerIssue.Warning);
    }

    [Fact]
    public async Task What_would_go_again_and_again_from_its_closing_on_goes_once()
    {
        var (c, node, late) = await Made(Closing(Step("P5D", At("[مهلت]", Role("کارشناس اعتبارات"), "P1D"))));
        Clean(c);
        Assert.Null(Text(Assert.Single(node.Arr("escalations")!), "repeat"));
        Assert.Contains("در پایان مهلت به «کارشناس اعتبارات» خبر داده می‌شود", late);
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Message.Contains("یک بار فرستاده می‌شود"));
        // (as long as it is somebody's)
        (_, node, _) = await Made(Closing(Step("P5D", At("[مهلت]", Role("کارشناس اعتبارات"), "P1D")), "P3D"));
        Assert.Equal("P1D", Text(Assert.Single(node.Arr("escalations")!), "repeat"));
    }

    // ------------------------------------------------------------------------------------------ whose manager

    /// <summary>«… به مدیرش اطلاع داده شود» of work a role or a group does: the manager they share while nobody has taken it, and where they share none that of whoever asked — the preview says so.</summary>
    [Fact]
    public async Task Work_nobody_has_taken_yet_says_whose_manager_is_told()
    {
        foreach (var late in new[] { new PlanEscalation { Action = "notify" }, null })
        {
            var step = Step("P2D");
            step.Actor = Role("کارشناس اعتبارات");
            step.Escalation = late;
            if (late is null) step.Reminders.Add(new PlanReminder { At = "[مهلت]", Manager = true });
            var (c, node, told) = await Made(step);
            Clean(c);
            Assert.True(Assert.Single(node.Arr("escalations")!)!["queueManager"]!.GetValue<bool>());
            Assert.Contains("مدیر درخواست‌دهنده", Assert.Single(told));
        }
        // (one person has their own)
        var one = Step("P2D");
        one.Escalation = new PlanEscalation { Action = "notify" };
        Assert.Equal(["اگر در مهلت انجام نشد، به مدیر انجام‌دهنده خبر داده می‌شود"], (await Made(one)).Late);
    }

    // ------------------------------------------------------------------------------------------ a day of the clock

    [Theory]
    [InlineData("PT24H", "P1D", "۱ روز کاری")]
    [InlineData("PT48H", "P2D", "۲ روز کاری")]
    [InlineData("PT36H", "P1DT4H", "۱ روز و ۴ ساعت کاری")]
    public async Task A_day_and_a_night_are_one_working_day(string said, string due, string text)
    {
        var (c, node, _) = await Made(Step(said));
        Clean(c);
        Assert.Equal(due, Text(node.Obj("due"), "duration"));
        Assert.Equal(text, Kit.Step(c, "s1").Due);
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Severity == ComposerIssue.Info && i.Message.Contains(text));
    }

    [Theory]
    [InlineData("PT4H")]
    [InlineData("PT8H")]
    [InlineData("P2D")]
    public async Task Hours_of_one_day_stay_working_hours(string said)
    {
        var (c, node, _) = await Made(Step(said));
        Clean(c);
        Assert.Equal(said, Text(node.Obj("due"), "duration"));
    }

    [Fact]
    public async Task What_a_case_waits_for_counts_by_the_clock()
    {
        var c = await Compile(Plan("خرید", [new PlanStep { Id = "w", Name = "انتظار", Kind = StepKinds.Wait, Wait = "PT48H" }, Step(null)], Field("شرح")));
        Assert.Equal("PT48H", Model(c).Node("Event_w").Event!.Timer!.Value);
        Assert.False(Model(c).Node("Event_w").Event!.Timer!.BusinessTime);
    }

    /// <summary>«۱۰ روز کاری صبر می‌کنیم»: the timer counts the organisation's working days, and says so; hours past a day are days of work, as a deadline's are.</summary>
    [Theory]
    [InlineData("P10D", "P10D", "۱۰ روز کاری")]
    [InlineData("PT48H", "P2D", "۲ روز کاری")]
    public async Task What_a_case_waits_for_in_working_time_counts_by_the_calendar(string said, string timer, string text)
    {
        var c = await Compile(Plan("خرید", [new PlanStep { Id = "w", Name = "انتظار", Kind = StepKinds.Wait, Wait = said, WaitWorking = true }, Step(null)], Field("شرح")));
        Clean(c);
        var made = Model(c).Node("Event_w").Event!.Timer!;
        Assert.Equal((timer, true), (made.Value, made.BusinessTime));
        Assert.Equal(text, Kit.Step(c, "w").Due);
        // (a day the case knows is that day, however it was said)
        var day = await Compile(Plan("خرید", [new PlanStep { Id = "w", Name = "انتظار", Kind = StepKinds.Wait, Wait = "[تاریخ سفر]", WaitWorking = true }, Step(null)], Field("تاریخ سفر", "date", true)));
        Clean(day);
        Assert.False(Model(day).Node("Event_w").Event!.Timer!.BusinessTime);
    }
}
