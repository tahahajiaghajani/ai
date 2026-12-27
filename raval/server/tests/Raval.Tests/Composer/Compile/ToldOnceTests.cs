using System.Text.Json.Nodes;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using static Raval.Tests.Composer.Compiler.Kit;

namespace Raval.Tests.Composer.Compiler;

/// <summary>What concerns several steps is asked and told once: somebody nobody was found for, and steps without a deadline. And whoever started, asked whether they
/// are content, answers themselves.</summary>
public class ToldOnceTests
{
    private static PlanActor Unit(string name) => new() { Text = name, Kind = ActorKinds.Unit, Name = name };

    private static ComposerPlan Course() => Plan("دوره", [Task("a", "بررسی بودجه", Unit("واحد آموزش")), Approval("b", "تأیید معاون", Person("احمدی")), Task("c", "ثبت‌نام", Unit("واحد آموزش")),
        Task("d", "ثبت در پرونده", Unit("واحد آموزش"))], Field("عنوان", "text", true, "start"));

    [Fact]
    public async Task Somebody_nobody_was_found_for_is_asked_about_once()
    {
        var c = await Compile(Course());
        var asked = Assert.Single(c.Questions);
        Assert.Equal("actor:a", asked.Id);
        Assert.True(asked.Required);
        // (and no step is left without a word: the question is of all of them)
        Assert.DoesNotContain(c.Issues, i => i.Code == "no_actor" && i.Severity == ComposerIssue.Error);
    }

    [Fact]
    public async Task The_answer_is_for_every_step_of_that_name()
    {
        var c = await Compile(Course(), answers: [Answer("actor:a", "user:" + Ahmadi)]);
        Clean(c);
        Assert.Empty(c.Questions);
        foreach (var name in new[] { "بررسی بودجه", "ثبت‌نام", "ثبت در پرونده" })
            Assert.Contains(Ahmadi.ToString(), Model(c).Nodes.Values.Single(n => n.Name == name).Config["assignment"]!.ToJsonString());
    }

    /// <summary>One step answered for itself (its line in the draft was changed) keeps its own answer.</summary>
    [Fact]
    public async Task A_step_answered_for_itself_keeps_its_own()
    {
        var other = Guid.Parse("0190a000-0000-7000-8000-000000000002");
        var c = await Compile(Course(), answers: [Answer("actor:a", "user:" + Ahmadi), Answer("actor:c", "user:" + other)]);
        Clean(c);
        string Who(string name) => Model(c).Nodes.Values.Single(n => n.Name == name).Config["assignment"]!.ToJsonString();
        Assert.Contains(Ahmadi.ToString(), Who("بررسی بودجه"));
        Assert.Contains(other.ToString(), Who("ثبت‌نام"));
        Assert.Contains(Ahmadi.ToString(), Who("ثبت در پرونده"));
    }

    /// <summary>The units without a head are told at the first step that is a head's, not at each of them — and not for a notice, which finds somebody else.</summary>
    [Fact]
    public async Task Units_without_a_head_are_told_once()
    {
        PlanActor Head(string said) => new() { Text = said, Kind = ActorKinds.UnitManager, Name = said };
        ActorResolution Found() => new()
        {
            Rule = new JsonObject { ["rule"] = "unitManager", ["unitFrom"] = "initiator" }, Display = "مدیر واحد آغازکننده",
            Issues = [new ComposerIssue(ComposerIssue.Warning, "برای «شعبه ونک» مدیری تعریف نشده است.", null, Raval.Modules.Composer.Catalog.ComposerDirectory.NoHead)],
        };
        var directory = Directory();
        (directory.Fixed["مدیر واحد"], directory.Fixed["مدیر بخش"]) = (Found(), Found());
        var told = new PlanStep { Id = "n", Name = "اطلاع", Kind = StepKinds.Notify, Notice = new PlanNotice { To = Head("مدیر واحد") } };
        async Task<List<string?>> At(params PlanStep[] steps) => [.. (await Compile(Plan("خرید", steps, Field("شرح", "textarea", true, "start")), directory: directory)).Issues.Where(i => i.Message.Contains("مدیری تعریف نشده")).Select(i => i.Ref)];
        Assert.Equal(["b"], await At(told, Task("b", "بررسی", Head("مدیر واحد")), Approval("c", "تأیید", Head("مدیر بخش"))));
        Assert.Empty(await At(Task("a", "بررسی", Person("احمدی")), told));
    }

    [Fact]
    public async Task Two_names_are_two_questions()
    {
        var plan = Course();
        plan.Steps[3].Actor = Unit("کارگزینی");
        var c = await Compile(plan);
        Assert.Equal(["actor:a", "actor:d"], c.Questions.Select(q => q.Id));
    }

    /// <summary>«درخواست‌دهنده تأیید می‌کند که مشکل حل شده»: an approval of the engine's goes to the manager of whoever asked, by the four-eyes rule; theirs is to say.</summary>
    [Fact]
    public async Task Whoever_started_says_themselves_whether_it_is_done()
    {
        var mine = Approval("b", "تأیید درخواست‌دهنده", Initiator(), "previous");
        var c = await Compile(Plan("خرابی", [Task("a", "رفع خرابی", Person("احمدی")), mine], Field("شرح", "textarea", true, "start")));
        Clean(c);
        var node = Model(c).Nodes.Values.Single(n => n.Name == "تأیید درخواست‌دهنده");
        Assert.Equal("initiator", node.Config["assignment"]!["rule"]!.GetValue<string>());
        Assert.False(node.Config["approval"]?.GetValue<bool>() ?? false);
        Assert.Equal(["approve", "reject"], node.Config["outcomes"]!.AsArray().Select(o => o!["key"]!.GetValue<string>()));
        // a refusal goes back to whoever did the work
        var repair = Model(c).Nodes.Values.Single(n => n.Name == "رفع خرابی");
        var way = Out(Model(c), Out(Model(c), node.Id).Single().Target);
        Assert.Contains(way, f => f.Target == repair.Id);
        Assert.Contains(way, f => f.Expression?.Contains("approve") == true || f.Expression?.Contains("reject") == true);
        // (anybody else's approval stays the engine's)
        var theirs = await Compile(Plan("خرابی", [Task("a", "رفع خرابی", Person("احمدی")), Approval("b", "تأیید مدیر", Manager())], Field("شرح", "textarea", true, "start")));
        Assert.True(Model(theirs).Nodes.Values.Single(n => n.Name == "تأیید مدیر").Config["approval"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Steps_without_a_deadline_are_told_in_one_line()
    {
        var c = await Compile(Plan("خرید", [Task("a", "بررسی", Person("احمدی")), Task("b", "خرید", Person("احمدی"))], Field("شرح", "textarea", true, "start")));
        var told = Assert.Single(c.Issues, i => i.Code == "lint:no_due");
        Assert.Equal(ComposerIssue.Info, told.Severity);
        Assert.StartsWith("برای هیچ مرحله‌ای مهلت گفته نشده است", told.Message);

        var some = Plan("خرید", [Task("a", "بررسی", Person("احمدی")), Task("b", "خرید", Person("احمدی"))], Field("شرح", "textarea", true, "start"));
        some.Steps[0].Due = "P2D";
        told = Assert.Single((await Compile(some)).Issues, i => i.Code == "lint:no_due");
        Assert.StartsWith("برای «خرید» مهلت گفته نشده است", told.Message);
        some.Steps[1].Due = "P1D";
        Assert.DoesNotContain((await Compile(some)).Issues, i => i.Code == "lint:no_due");
    }

    [Fact]
    public async Task Of_many_steps_without_a_deadline_the_first_are_named()
    {
        var plan = Plan("خرید", [.. Enumerable.Range(1, 9).Select(i => Task("s" + i, "کار شمارهٔ " + i, Person("احمدی")))], Field("شرح", "textarea", true, "start"));
        plan.Steps[8].Due = "P1D";
        var told = Assert.Single((await Compile(plan)).Issues, i => i.Code == "lint:no_due");
        Assert.Contains(" و … مهلت گفته نشده است", told.Message);
        Assert.Equal(6, told.Message.Split('«').Length - 2);
    }
}
