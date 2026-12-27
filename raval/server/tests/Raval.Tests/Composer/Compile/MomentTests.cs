using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>
/// Deadlines and waits by a day the case knows (docs/spec/COMPOSER.md §3.4: «تا تاریخ تحویل»، «سه روز قبل از تاریخ سفر»), worked out as the engine works
/// them out, and what a case does by itself when somebody is late.
/// </summary>
public class MomentTests
{
    private static readonly DateTime Now = Jalali.ToUtc(1405, 4, 10, 9);
    private static readonly CalendarSnapshot Cal = CalendarSnapshot.From(new CalendarSettings(), []);

    private static PlanStep Due(PlanStep step, string due) { step.Due = due; return step; }
    private static PlanStep Late(PlanStep step, string action, string after = "") { step.Escalation = new PlanEscalation { Action = action, After = after }; return step; }
    private static PlanStep Wait(string id, string until) => new() { Id = id, Name = "انتظار", Kind = StepKinds.Wait, Wait = until };
    private static PlanStep Work(string id = "s1", string name = "تحویل کالا") => Task(id, name, Person("احمدی"));

    /// <summary>When the engine would have the step done, with what was entered.</summary>
    private static DateTime? DueOf(Composition c, string node, params (string Label, object? Value)[] entered)
    {
        var due = Model(c).Node(node).Obj("due")!;
        Assert.True(due["businessTime"]!.GetValue<bool>());
        return Told(due["expression"]!.GetValue<string>(), c, entered);
    }

    private static DateTime? Told(string expression, Composition c, (string Label, object? Value)[] entered) =>
        EngineRun.DueValue(Value(expression, c, entered), Now, true, Cal, "مهلت");

    private static JsonNode? Value(string expression, Composition c, (string Label, object? Value)[] entered) =>
        Expressions.Evaluate(expression, entered.ToDictionary(e => FieldOf(c, e.Label).Key, e => e.Value is null ? null : (JsonNode?)JsonValue.Create(e.Value)));

    /// <summary>When the engine would let a wait go on: a timer's date is never empty.</summary>
    private static DateTime Until(Composition c, string node, params (string Label, object? Value)[] entered)
    {
        var timer = Model(c).Node(node).Event!.Timer!;
        Assert.Equal("date", timer.Type);
        Assert.True(TimerSpec.IsExpression(timer.Value));
        var value = Value(TimerSpec.StripExpression(timer.Value), c, entered);
        Assert.True(TimerSpec.TryParseDate(value!.GetValue<string>(), out var at), value.ToJsonString());
        return at;
    }

    // ------------------------------------------------------------------------------------------ deadlines

    [Fact]
    public async Task By_a_date_the_whole_of_that_day_is_theirs()
    {
        var c = await Compile(Plan("خرید", [Due(Work(), "[تاریخ تحویل]")], Field("تاریخ تحویل", "date", true, "start")));
        Clean(c);
        Assert.Equal(Jalali.ToUtc(1405, 5, 20, 23, 59), DueOf(c, "Activity_s1", ("تاریخ تحویل", "2026-08-11")));
        Assert.Equal("تا پایان روز «تاریخ تحویل»", Step(c, "s1").Due);
    }

    [Theory]
    [InlineData("[تاریخ سفر] - P3D", 17, "تا ۳ روز پیش از «تاریخ سفر»")]
    [InlineData("[تاریخ سفر] + P1W", 27, "تا ۱ هفته پس از «تاریخ سفر»")]
    [InlineData("[تاریخ سفر] – p3d", 17, "تا ۳ روز پیش از «تاریخ سفر»")]
    // part of a day before a date is the day before it
    [InlineData("[تاریخ سفر] - PT4H", 19, "تا ۴ ساعت پیش از «تاریخ سفر»")]
    public async Task So_long_before_or_after_a_date(string due, int day, string text)
    {
        var c = await Compile(Plan("مأموریت", [Due(Work(), due)], Field("تاریخ سفر", "date", true, "start")));
        Clean(c);
        Assert.Equal(Jalali.ToUtc(1405, 5, day, 23, 59), DueOf(c, "Activity_s1", ("تاریخ سفر", "2026-08-11")));
        Assert.Equal(text, Step(c, "s1").Due);
    }

    [Theory]
    [InlineData("[زمان جلسه]", 10, 30)]
    [InlineData("[زمان جلسه] - PT2H", 8, 30)]
    [InlineData("[زمان جلسه] - PT90M", 9, 0)]
    [InlineData("[زمان جلسه] + PT1H", 11, 30)]
    public async Task By_a_time_of_a_day(string due, int hour, int minute)
    {
        var c = await Compile(Plan("جلسه", [Due(Work(), due)], Field("زمان جلسه", "datetime", true, "start")));
        Clean(c);
        Assert.Equal(Jalali.ToUtc(1405, 5, 20, hour, minute), DueOf(c, "Activity_s1", ("زمان جلسه", "2026-08-11T10:30")));
    }

    [Fact]
    public async Task By_as_many_days_as_was_entered()
    {
        var c = await Compile(Plan("خرید", [Due(Work(), "[مهلت تحویل]")], Field("مهلت تحویل", "number", true, "start")));
        Clean(c);
        // (three working days from a Wednesday morning)
        Assert.Equal(Cal.Add(Now, IsoDuration.Parse("P3D"), business: true), DueOf(c, "Activity_s1", ("مهلت تحویل", 3)));
    }

    [Fact]
    public async Task By_the_end_of_the_day_it_begins_on()
    {
        var c = await Compile(Plan("خرید", [Due(Work(), "[امروز]")], Field("شرح")));
        Clean(c);
        var today = Jalali.ToTehran(DateTime.UtcNow).Date;
        Assert.Equal(Jalali.FromTehran(today.AddHours(23).AddMinutes(59)), DueOf(c, "Activity_s1"));
        Assert.Equal("تا پایان همان روز", Step(c, "s1").Due);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_date_nobody_entered_gives_no_deadline(bool empty)
    {
        var c = await Compile(Plan("خرید", [Due(Work(), "[تاریخ تحویل] - P1D")], Field("تاریخ تحویل", "date", false, "start")));
        Clean(c);
        Assert.Null(empty ? DueOf(c, "Activity_s1", ("تاریخ تحویل", null)) : DueOf(c, "Activity_s1"));
        Assert.Equal(Jalali.ToUtc(1405, 5, 19, 23, 59), DueOf(c, "Activity_s1", ("تاریخ تحویل", "2026-08-11")));
    }

    [Fact]
    public async Task By_a_date_an_earlier_step_enters()
    {
        var c = await Compile(Plan("خرید", [Task("s1", "سفارش", Person("احمدی"), "تاریخ تحویل"), Due(Work("s2"), "[تاریخ تحویل]")], Field("تاریخ تحویل", "date", true, "s1")));
        Clean(c);
        Assert.Equal(Jalali.ToUtc(1405, 5, 20, 23, 59), DueOf(c, "Activity_s2", ("تاریخ تحویل", "2026-08-11")));
    }

    [Theory]
    [InlineData("[تاریخ تحویل]", "تاریخ تحویل", "date", "s1", "پیش از «تحویل کالا» وارد نمی‌شود")]
    [InlineData("[تاریخ ارسال]", "تاریخ تحویل", "date", "start", "در فرم‌ها نیست")]
    [InlineData("[نشانی]", "نشانی", "text", "start", "تاریخ نیست")]
    [InlineData("[تعداد] - P1D", "تعداد", "number", "start", "تاریخ نیست")]
    public async Task What_cannot_be_the_day_is_told_and_no_deadline_is_set(string due, string label, string type, string step, string says)
    {
        var c = await Compile(Plan("خرید", [Due(Work(), due)], Field(label, type, true, step)));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Contains(c.Issues, i => i.Severity == ComposerIssue.Warning && i.Ref == "s1" && i.Message.Contains(says) && i.Message.Contains("مهلتی گذاشته نشد"));
        Assert.Null(Model(c).Node("Activity_s1").Obj("due"));
        Assert.Null(Step(c, "s1").Due);
    }

    [Fact]
    public async Task A_shift_that_is_no_length_of_time_is_an_error_to_repair()
    {
        var c = await Compile(Plan("خرید", [Due(Work(), "[تاریخ تحویل] - P0D")], Field("تاریخ تحویل", "date", true, "start")));
        Assert.Equal("s1", Issue(c, "bad_duration").Ref);
    }

    [Fact]
    public async Task The_whole_case_by_a_day_of_its_start_form()
    {
        var plan = Plan("خرید", [Work()], Field("تاریخ نیاز", "date", true, "start"), Field("تاریخ تحویل", "date", true, "s1"));
        plan.CaseDue = "[تاریخ نیاز] - P2D";
        var c = await Compile(plan);
        Clean(c);
        var due = Model(c).Config["due"]!["expression"]!.GetValue<string>();
        Assert.Equal(Jalali.ToUtc(1405, 5, 18, 23, 59), Told(due, c, [("تاریخ نیاز", "2026-08-11")]));
        // (a case begun without it — by an event, by another process — has none)
        Assert.Null(Told(due, c, []));

        plan.CaseDue = "[تاریخ تحویل]";
        c = await Compile(plan);
        Assert.Null(Model(c).Config["due"]);
        Assert.Contains(c.Issues, i => i.Message.Contains("در آغاز پرونده وارد نمی‌شود"));
    }

    // ------------------------------------------------------------------------------------------ waits

    [Fact]
    public async Task Waits_for_the_day_and_for_so_long_before_it()
    {
        var c = await Compile(Plan("مأموریت", [Wait("w1", "[تاریخ سفر] - P3D"), Work("a"), Wait("w2", "[تاریخ سفر]"), Work("b"), Wait("w3", "[تاریخ سفر] + P1D"), Work("c")],
            Field("تاریخ سفر", "date", true, "start")));
        Clean(c);
        (string, object?)[] entered = [("تاریخ سفر", "2026-08-11")];
        // the beginning of the day
        Assert.Equal(Jalali.ToUtc(1405, 5, 17), Until(c, "Event_w1", entered));
        Assert.Equal(Jalali.ToUtc(1405, 5, 20), Until(c, "Event_w2", entered));
        Assert.Equal(Jalali.ToUtc(1405, 5, 21), Until(c, "Event_w3", entered));
        Assert.Equal(["تا ۳ روز پیش از «تاریخ سفر»", "تا «تاریخ سفر»", "تا پایان روز «تاریخ سفر»"], new[] { "w1", "w2", "w3" }.Select(id => Step(c, id).Due!));
    }

    [Fact]
    public async Task A_wait_for_a_date_nobody_entered_is_over()
    {
        var c = await Compile(Plan("مأموریت", [Wait("w1", "[تاریخ سفر]"), Work("a")], Field("تاریخ سفر", "date", false, "start")));
        Clean(c);
        Assert.InRange(Until(c, "Event_w1"), DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(Jalali.ToUtc(1405, 5, 20), Until(c, "Event_w1", ("تاریخ سفر", "2026-08-11")));
    }

    [Fact]
    public async Task A_wait_for_what_is_no_day_is_told_and_waits_for_nothing()
    {
        var c = await Compile(Plan("مأموریت", [Wait("w1", "[مقصد]"), Work("a")], Field("مقصد", "text", true, "start")));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Contains(c.Issues, i => i.Ref == "w1" && i.Message.Contains("انتظاری گذاشته نشد"));
        Assert.Equal("PT0S", Model(c).Node("Event_w1").Event!.Timer!.Value);
    }

    // ------------------------------------------------------------------------------------------ who is late

    [Fact]
    public async Task Whoever_is_late_past_a_date_is_reminded_themselves_and_their_manager_told()
    {
        var c = await Compile(Plan("خرید", [Late(Due(Work(), "[تاریخ تحویل]"), "remind")], Field("تاریخ تحویل", "date", true, "start")));
        Clean(c);
        // (the engine's own reminders count from the task's beginning only)
        var node = Model(c).Node("Activity_s1");
        Assert.Null(node.Arr("reminders"));
        var own = Assert.Single(node.Arr("escalations")!)!;
        Assert.Equal(("deadline", "notify", "user"), (own["on"]!.GetValue<string>(), own["action"]!.GetValue<string>(), own["to"]!["rule"]!.GetValue<string>()));

        c = await Compile(Plan("خرید", [Late(Due(Work(), "[تاریخ تحویل]"), "notify", "P2D")], Field("تاریخ تحویل", "date", true, "start")));
        Clean(c);
        var level = Assert.Single(Model(c).Node("Activity_s1").Arr("escalations")!)!;
        Assert.Equal(("pastDeadline", "P2D", "notify"), (level["on"]!.GetValue<string>(), level["after"]!.GetValue<string>(), level["action"]!.GetValue<string>()));
    }

    private static FlowNode TimerOf(ProcessModel m, string node) => Assert.Single(m.BoundariesOf(node));

    [Fact]
    public async Task Closed_by_itself_when_nobody_answers_in_time()
    {
        var c = await Compile(Plan("خرید", [Late(Due(Approval("s1", "تأیید", Person("احمدی")), "P5D"), "end"), Work("s2")], Field("شرح")));
        Clean(c);
        var m = Model(c);
        var timer = TimerOf(m, "Activity_s1");
        Assert.Equal(("duration", "P5D", true, true), (timer.Event!.Timer!.Type, timer.Event.Timer.Value, timer.CancelActivity, timer.Bool("businessTime")));
        var end = m.Node(Assert.Single(Out(m, timer.Id)).Target);
        Assert.Equal((NodeTypes.EndEvent, "مهلت گذشت"), (end.Type, end.Name));
        Assert.Equal(["اگر در مهلت انجام نشد، پرونده خودکار پایان می‌یابد"], Step(c, "s1").Late);
        // (nobody else is told: there is nothing left to do)
        Assert.Null(m.Node("Activity_s1").Arr("escalations"));
    }

    [Theory]
    [InlineData("P5D", "", "P5D")]
    [InlineData("P5D", "P2D", "P7D")]
    [InlineData(null, "P3D", "P3D")]
    public async Task Counted_from_the_beginning_of_the_step(string? due, string after, string timer)
    {
        var c = await Compile(Plan("خرید", [Late(Due(Work(), due!), "end", after)], Field("شرح")));
        Clean(c);
        Assert.Equal(timer, TimerOf(Model(c), "Activity_s1").Event!.Timer!.Value);
    }

    [Fact]
    public async Task Without_a_deadline_nothing_closes_and_it_is_told()
    {
        var c = await Compile(Plan("خرید", [Late(Work(), "end")], Field("شرح")));
        Assert.False(c.HasErrors, Describe(c));
        Assert.Empty(Model(c).BoundariesOf("Activity_s1"));
        Assert.Contains(c.Issues, i => i.Ref == "s1" && i.Severity == ComposerIssue.Warning && i.Message.Contains("مهلتی ندارد"));
        Assert.Empty(Step(c, "s1").Late);
    }

    [Fact]
    public async Task Goes_on_without_them()
    {
        // past the approval's outcome: nobody refused
        var c = await Compile(Plan("خرید", [Late(Due(Approval("s1", "تأیید", Person("احمدی")), "P2D"), "continue"), Work("s2")], Field("شرح")));
        Clean(c);
        var m = Model(c);
        Assert.Equal("Activity_s2", Assert.Single(Out(m, TimerOf(m, "Activity_s1").Id)).Target);
        Assert.Equal(["اگر در مهلت انجام نشد، خودکار به مرحلهٔ بعد می‌رود"], Step(c, "s1").Late);
    }

    [Fact]
    public async Task On_a_branch_beside_others_the_case_ends_as_a_whole_and_going_on_waits_for_the_others()
    {
        PlanStep Together(params PlanStep[] each) => new() { Id = "p", Name = "هم‌زمان", Kind = StepKinds.Parallel, Branches = [.. each.Select(s => new PlanBranch { Steps = [s] })] };
        var c = await Compile(Plan("خرید", [Together(Late(Due(Work("a", "نظر فنی"), "P2D"), "end"), Late(Due(Work("b", "نظر مالی"), "P2D"), "continue")), Work("s2")], Field("شرح")));
        Clean(c);
        var m = Model(c);
        Assert.True(m.Node(Assert.Single(Out(m, TimerOf(m, "Activity_a").Id)).Target) is { Type: NodeTypes.EndEvent, Event.Kind: EventKinds.Terminate });
        // (whichever comes first, the task or its time, one of them comes to the join)
        var either = m.Node(Assert.Single(Out(m, TimerOf(m, "Activity_b").Id)).Target);
        Assert.Equal(NodeTypes.ExclusiveGateway, either.Type);
        FlowTo(m, "Activity_b", either.Id);
        Assert.Equal(NodeTypes.ParallelGateway, m.Node(Assert.Single(Out(m, either.Id)).Target).Type);
    }

    [Fact]
    public async Task By_a_date_the_timer_is_that_day_and_none_where_it_is_empty()
    {
        var c = await Compile(Plan("خرید", [Late(Due(Work(), "[تاریخ تحویل]"), "end")], Field("تاریخ تحویل", "date", true, "start")));
        Clean(c);
        var timer = TimerOf(Model(c), "Activity_s1").Id;
        Assert.Equal(Jalali.ToUtc(1405, 5, 20, 23, 59), Until(c, timer, ("تاریخ تحویل", "2026-08-11")));

        c = await Compile(Plan("خرید", [Late(Due(Work(), "[تاریخ تحویل]"), "end")], Field("تاریخ تحویل", "date", false, "start")));
        Clean(c);
        Assert.Equal(Jalali.ToUtc(1405, 5, 20, 23, 59), Until(c, timer, ("تاریخ تحویل", "2026-08-11")));
        // (a timer must have a date: one nobody meets)
        Assert.True(Until(c, timer) > DateTime.UtcNow.AddYears(5));
    }

    [Fact]
    public async Task What_a_step_enters_may_be_missing_where_the_case_went_on_without_it()
    {
        PlanStep then = Work("s2"); then.OnlyIf = When("مبلغ", "gt", "۱۰۰۰");
        var c = await Compile(Plan("خرید", [Late(Due(Task("s1", "برآورد", Person("احمدی"), "مبلغ"), "P2D"), "continue"), then], Field("مبلغ", "number", true, "s1")));
        Clean(c);
        var expression = Assert.Single(Model(c).Flows.Values, f => f.Target == "Activity_s2").Expression!;
        Assert.False(Holds(expression, new { }));
        Assert.True(Holds(expression, new Dictionary<string, object> { [FieldOf(c, "مبلغ").Key] = 2000 }));
    }
}
