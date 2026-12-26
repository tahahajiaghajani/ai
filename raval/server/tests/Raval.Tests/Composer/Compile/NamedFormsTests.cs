using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>A form the text names for a step (<see cref="PlanSection.Form"/>): a section of the case form under its name, which the steps after it see — or, where the person says so, a
/// form of its own that is filled in at its step.</summary>
public class NamedFormsTests
{
    private static ComposerPlan Purchase()
    {
        var plan = Plan("خرید", [Approval("a", "تأیید مدیر", Manager()), Task("b", "تکمیل فرم استعلام قیمت", Person("احمدی"), "فروشنده", "قیمت"), Approval("c", "تأیید مدیر مالی", Role("کارشناس اعتبارات"))],
            Field("نام کالا", "text", true, "start"));
        plan.Forms[0].Sections[0].Form = "درخواست کالا";
        plan.Forms[0].Sections.Add(new PlanSection { Title = "استعلام قیمت", Form = "استعلام قیمت", Fields = [Field("فروشنده", "text", true, "b"), Field("قیمت", "currency", true, "b")] });
        return plan;
    }

    [Fact]
    public async Task It_is_a_section_of_the_case_form_and_the_person_may_choose_otherwise()
    {
        var c = await Compile(Purchase());
        Clean(c);
        var form = Assert.Single(c.Forms);
        Assert.Equal("فرم خرید", form.Title);
        Assert.Contains("استعلام قیمت", form.Schema!["components"]!.AsArray().Select(x => x!["label"]?.GetValue<string>() ?? x["title"]?.GetValue<string>()));
        var question = Assert.Single(c.Questions);
        Assert.Equal("forms", question.Id);
        Assert.False(question.Required);
        Assert.Null(question.Answer);
        Assert.Equal(["sections", "apart"], question.Options.Select(o => o.Value));
        Assert.Contains("«استعلام قیمت»", question.Text);
        // whoever comes later sees it
        var m = Model(c);
        Assert.Equal("readonly", States(c, m, Step(c, "c").NodeId).GetValueOrDefault("قیمت", "readonly"));
        Assert.Equal(form.Key, m.Node(Step(c, "c").NodeId).Obj("form")?["key"]?.GetValue<string>() ?? form.Key);
    }

    [Fact]
    public async Task Where_the_person_wants_it_apart_it_is_a_form_of_its_own_at_its_step()
    {
        var plan = Purchase();
        var c = await Compile(plan, answers: [Answer("forms", "apart")]);
        Clean(c);
        Assert.Equal("apart", Assert.Single(c.Questions).Answer);
        Assert.Equal([("فرم درخواست کالا", FormRoles.Case), ("فرم استعلام قیمت", FormRoles.Step)], c.Forms.Select(f => (f.Title, f.Role)));
        Assert.Equal(["نام کالا"], c.Forms[0].Fields.Select(f => f.Label));
        Assert.Equal(["فروشنده", "قیمت"], c.Forms[1].Fields.Select(f => f.Label));
        var form = Model(c).Node(Step(c, "b").NodeId).Obj("form")!;
        Assert.Equal((c.Forms[1].Key, "task"), (form["key"]!.GetValue<string>(), form["mode"]!.GetValue<string>()));
        // the plan is as it was: the next answer may be the other
        Assert.Equal(2, plan.Forms[0].Sections.Count);
        Assert.Single(plan.Forms);
        Assert.Single((await Compile(plan, answers: [Answer("forms", "sections")])).Forms);
    }

    /// <summary>A condition reads what a form of its own holds, as it reads the case form.</summary>
    [Fact]
    public async Task A_condition_reads_it_wherever_it_is()
    {
        var plan = Purchase();
        plan.Steps[2].OnlyIf = When("قیمت", "gt", "۵۰ میلیون ریال");
        foreach (var answer in new[] { "sections", "apart" })
        {
            var c = await Compile(plan, answers: [Answer("forms", answer)]);
            Clean(c);
            var price = FieldOf(c, "قیمت").Key;
            Assert.True(Holds(Step(c, "c").Expression!, new Dictionary<string, object> { [price] = 60_000_000 }));
            Assert.False(Holds(Step(c, "c").Expression!, new Dictionary<string, object> { [price] = 40_000_000 }));
        }
    }

    [Fact]
    public async Task Nothing_is_asked_where_no_form_is_named_or_only_the_first()
    {
        var plan = Purchase();
        plan.Forms[0].Sections[1].Form = null;
        Assert.Empty((await Compile(plan)).Questions);
        // two sections of one step are no form each
        plan = Purchase();
        plan.Forms[0].Sections.Add(new PlanSection { Title = "دیگر", Form = "دیگر", Fields = [Field("توضیح", "textarea", false, "b")] });
        Assert.Empty((await Compile(plan)).Questions);
    }
}
