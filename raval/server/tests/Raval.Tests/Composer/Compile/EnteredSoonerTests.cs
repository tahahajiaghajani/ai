using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>
/// A condition over what is only entered after it («تا ۱۰ میلیون با رئیس شعبه، بیش از آن با مدیر مالی. کارمند شرح و مبلغ را ثبت می‌کند»): it would find nothing and send every case one way, so who
/// enters it before is asked (docs/spec/COMPOSER.md §3.5), and they do.
/// </summary>
public class EnteredSoonerTests
{
    private const string Asked = "entered:مبلغ";

    private static ComposerPlan Bands(string by = "z", params PlanStep[] first)
    {
        var decision = new PlanStep
        {
            Id = "d", Name = "مبلغ؟", Kind = StepKinds.Decision,
            Branches =
            [
                new PlanBranch { When = When("مبلغ", "lte", "۱۰ میلیون تومان"), Steps = [Approval("s", "تأیید رئیس شعبه", Person("احمدی"))] },
                new PlanBranch { Otherwise = true, Steps = [Approval("b", "تأیید مدیر مالی", Person("احمدی"))] },
            ],
        };
        return Plan("خرید", [.. first, decision, Task("z", "ثبت شرح خرید", Initiator(), "شرح خرید", "مبلغ")], Field("شرح خرید", "textarea", true, "z"), Field("مبلغ", "currency", true, by));
    }

    [Fact]
    public async Task Who_enters_what_is_decided_on_before_it_is_entered_is_asked()
    {
        var c = await Compile(Bands("z", Task("a", "بررسی", Person("احمدی"))));
        Assert.False(c.HasErrors, Describe(c));
        Assert.True(c.HasOpenQuestions);
        var asked = Assert.Single(c.Questions);
        Assert.Equal((Asked, "field", "d"), (asked.Id, asked.Kind, asked.About));
        Assert.Contains("«مبلغ»", asked.Text);
        Assert.Contains("«ثبت شرح خرید»", asked.Text);
        Assert.Equal(["start", "step:a"], asked.Options.Select(o => o.Value));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("step:a")]
    public async Task Whoever_is_chosen_enters_it_and_the_case_goes_by_what_they_entered(string by)
    {
        var c = await Compile(Bands("z", Task("a", "بررسی", Person("احمدی"))), answers: [Answer(Asked, by)]);
        Clean(c);
        Assert.Empty(c.Questions);
        var m = Model(c);
        Assert.Equal("required", States(c, m, by == "start" ? "StartEvent_1" : "Activity_a")["مبلغ"]);
        var way = FlowTo(m, "Gateway_d", "Activity_s").Expression!;
        var amount = FieldOf(c, "مبلغ").Key;
        Assert.True(Holds(way, new Dictionary<string, object> { [amount] = 50_000_000 }));
        Assert.False(Holds(way, new Dictionary<string, object> { [amount] = 500_000_000 }));
        // (whoever the text has enter it later still sees it, and may put it right)
        Assert.Equal("required", States(c, m, "Activity_z")["مبلغ"]);
    }

    /// <summary>An answer that is no step of the plan, or not one a person does, settles nothing.</summary>
    [Fact]
    public async Task An_answer_that_names_nobody_leaves_it_open()
    {
        Assert.True((await Compile(Bands(), answers: [Answer(Asked, "step:nobody")])).HasOpenQuestions);
        Assert.True((await Compile(Bands(), answers: [Answer(Asked, "بعداً")])).HasOpenQuestions);
    }

    [Fact]
    public async Task What_is_entered_before_is_asked_about_by_nobody()
    {
        // at the start, by an earlier step, by one that some cases do, and beside it on another way of the same time
        Clean(await Compile(Bands("start")));
        Clean(await Compile(Bands("a", Task("a", "برآورد", Person("احمدی"), "مبلغ"))));
        var some = Task("a", "برآورد", Person("احمدی"), "مبلغ");
        some.OnlyIf = When("شرح", "notEmpty");
        var plan = Bands("a", some);
        plan.Forms[0].Sections[0].Fields.Add(Field("شرح", "text", false, "start"));
        Clean(await Compile(plan));
    }

    /// <summary>A step only some cases need, by what it enters itself; and the other of two that are compared.</summary>
    [Fact]
    public async Task A_step_that_asks_for_what_it_enters_itself_and_the_other_of_two()
    {
        var own = Task("a", "ثبت جریمه", Person("احمدی"), "جریمه");
        own.OnlyIf = When("جریمه", "gt", "۰");
        Assert.Equal("entered:جریمه", Assert.Single((await Compile(Plan("خرید", [own], Field("شرح", "text", true, "start"), Field("جریمه", "currency", true, "a")))).Questions).Id);

        var check = Approval("a", "تأیید", Person("احمدی"));
        check.OnlyIf = When("مبلغ", "gt", "[سقف]");
        var c = await Compile(Plan("خرید", [check, Task("b", "ثبت سقف", Person("احمدی"), "سقف")], Field("مبلغ", "currency", true, "start"), Field("سقف", "currency", true, "b")));
        Assert.Equal("entered:سقف", Assert.Single(c.Questions).Id);
    }

    /// <summary>What a formula works out, or a form of one step holds, cannot be asked for sooner by itself: it is told.</summary>
    [Fact]
    public async Task What_no_earlier_step_could_be_asked_for_is_told()
    {
        var total = Field("مبلغ کل", "currency", false);
        total.Formula = "[تعداد] * [قیمت واحد]";
        var check = Approval("a", "تأیید", Person("احمدی"));
        check.OnlyIf = When("مبلغ کل", "gt", "۱۰ میلیون ریال");
        var c = await Compile(Plan("خرید", [check, Task("b", "ثبت قیمت", Person("احمدی"), "قیمت واحد")], Field("تعداد", "number", true, "start"), Field("قیمت واحد", "currency", true, "b"), total));
        Clean(c);
        Assert.Contains(c.Issues, i => i.Ref == "a" && i.Severity == ComposerIssue.Warning && i.Message.Contains("«مبلغ کل»") && i.Message.Contains("یک راه می‌روند"));
    }
}
